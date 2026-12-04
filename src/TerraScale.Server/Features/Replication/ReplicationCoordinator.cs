using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct BookmarkReached(string DatabaseKey);

public readonly record struct BookmarkTimedOut(string DatabaseKey, CausalBookmark Bookmark);

public readonly union BookmarkWaitOutcome(BookmarkReached, BookmarkTimedOut, StorageFailure);

public sealed partial class ReplicationCoordinator : IDisposable
{
    private const int OutboundCapacity = 4096;
    private const int MaxCoalescedEntries = 1024;
    private const int MaxPullRoundsPerSync = 64;
    private const int MaxPeerParallelism = 8;
    private const int BlobHealEveryTicks = 15;
    private const int MaxPushSkips = 4096;

    private readonly DocumentEngine _engine;
    private readonly ReplicationConfig _config;
    private readonly PeerDiscovery _discovery;
    private readonly PeerHttpClient _client;
    private readonly ReplicatedBlobSync _blobSync;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ReplicationCoordinator> _logger;
    private readonly Dictionary<string, long> _lastPushedSeq = new(StringComparer.Ordinal);
    private readonly AsyncLocal<CommitBookmarkSlot?> _currentSlot = new();
    private readonly Channel<CommittedOpBatch> _outbound = Channel.CreateBounded<CommittedOpBatch>(
        new BoundedChannelOptions(OutboundCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TaskCompletionSource> _pulses = new(StringComparer.Ordinal);
    private readonly KeyedGatePool _pullGates = new();
    private readonly KeyedGatePool _bootstrapGates = new();
    private readonly ActiveDatabaseSet _active;
    private readonly IDisposable[] _subscriptions;
    private readonly Lock _pushedLock = new();
    private Func<string, bool>? _coldChecker;
    private Func<string, long>? _restoreEpochChecker;
    private int _seeded;
    private int _blobHealRequested = 1;
    private long _droppedOutboundBatches;

    public ReplicationCoordinator(
        DocumentEngine engine,
        ReplicationConfig config,
        PeerDiscovery discovery,
        PeerHttpClient client,
        ReplicatedBlobSync blobSync,
        TimeProvider timeProvider,
        ILogger<ReplicationCoordinator> logger)
    {
        _engine = engine;
        _config = config;
        _discovery = discovery;
        _client = client;
        _blobSync = blobSync;
        _timeProvider = timeProvider;
        _logger = logger;
        _active = new ActiveDatabaseSet(timeProvider, config.ActiveRetention);
        _active.Touch(SystemStore.SystemDb);
        _subscriptions =
        [
            engine.AddLocalCommitListener(OnLocalCommit),
            engine.AddRemoteApplyListener(OnRemoteApplied),
            engine.AddDatabaseOpenedListener(OnDatabaseOpened),
            engine.AddDatabaseDeletedListener(OnDatabaseDeleted),
        ];
    }

    public long DroppedOutboundBatches => Interlocked.Read(ref _droppedOutboundBatches);

    public static bool IsReplicableDatabaseKey(string? databaseKey) =>
        databaseKey is { Length: > 0 } key
        && (key == SystemStore.SystemDb
            || (key.Length > 2
                && key.StartsWith("p_", StringComparison.Ordinal)
                && key.AsSpan().IndexOfAny('/', '\\', '\0') < 0
                && !key.Contains("..", StringComparison.Ordinal)));

    public CommitBookmarkSlot BeginCommitScope()
    {
        var slot = new CommitBookmarkSlot();
        _currentSlot.Value = slot;
        return slot;
    }

    public async Task PushLoopAsync(CancellationToken cancellationToken)
    {
        var reader = _outbound.Reader;
        while (await reader.WaitToReadAsync(cancellationToken))
        {
            var pending = new Dictionary<string, List<OpLogEntry>>(StringComparer.Ordinal);
            var drained = 0;
            while (drained < MaxCoalescedEntries && reader.TryRead(out var batch))
            {
                if (!pending.TryGetValue(batch.DatabaseKey, out var entries))
                {
                    entries = [];
                    pending[batch.DatabaseKey] = entries;
                }

                entries.AddRange(batch.Entries);
                drained += batch.Entries.Count;
            }

            var system = pending.Remove(SystemStore.SystemDb, out var systemEntries) ? systemEntries : null;
            if (system is { Count: > 0 })
            {
                await PushToPeersAsync(await BuildPushRequestAsync(SystemStore.SystemDb, system, cancellationToken), cancellationToken);
            }

            foreach (var (databaseKey, entries) in pending)
            {
                if (entries.Count > 0)
                {
                    await PushToPeersAsync(await BuildPushRequestAsync(databaseKey, entries, cancellationToken), cancellationToken);
                }
            }
        }
    }

    public void Dispose()
    {
        for (var i = 0; i < _subscriptions.Length; i++)
        {
            _subscriptions[i].Dispose();
        }

        _pullGates.Dispose();
        _bootstrapGates.Dispose();
    }

    public async Task AntiEntropyLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_config.AntiEntropyInterval, _timeProvider);
        SeedActiveFromRecentFiles();
        var tick = 0L;
        do
        {
            await RunAntiEntropyRoundAsync(cancellationToken);
            await RunCatchUpAsync(cancellationToken);
            var healDue = tick % BlobHealEveryTicks == 0;
            if (Interlocked.Exchange(ref _blobHealRequested, 0) == 1 || healDue)
            {
                await SyncMissingBlobsFromPeersAsync(cancellationToken);
            }

            tick++;
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    public async ValueTask SyncMissingBlobsFromPeersAsync(CancellationToken cancellationToken)
    {
        var healed = await _blobSync.HealMissingBlobsAsync(cancellationToken);
        if (!healed)
        {
            Volatile.Write(ref _blobHealRequested, 1);
        }
    }

    public async ValueTask<ApplyRemoteBatchOutcome> ApplyIncomingBatchAsync(
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip>? skipped,
        CancellationToken cancellationToken)
    {
        var isSystem = databaseKey == SystemStore.SystemDb;
        var pendingDeletes = isSystem
            ? await _blobSync.CollectPendingDeletesAsync(entries, cancellationToken)
            : PendingBlobDeletes.None;
        var outcome = await _engine.ApplyRemoteBatchAsync(databaseKey, entries, sourcePeerNode, cursorAdvance, skipped, cancellationToken);
        return outcome switch
        {
            ApplyRemoteBatchResult result => await CompleteApplyAsync(databaseKey, isSystem, result, pendingDeletes, sourcePeerNode, cancellationToken),
            ApplyRemoteBatchPartial partial => await CompletePartialAsync(databaseKey, isSystem, partial, pendingDeletes, sourcePeerNode, cancellationToken),
            StorageFailure failure => failure,
        };
    }

    public async ValueTask<BookmarkWaitOutcome> WaitForBookmarkAsync(
        string databaseKey,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        if (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
            && _engine.Clock.Current() >= bookmark.Hlc)
        {
            return new BookmarkReached(databaseKey);
        }

        var started = _timeProvider.GetTimestamp();
        Task<long>? targetedPull = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var pulse = RegisterPulse(databaseKey);
            var effective = EffectiveBookmark(bookmark, targetedPull);
            CheckWatermarkOutcome check = effective.Hlc <= 0
                ? true
                : await _engine.HasReachedBookmarkAsync(databaseKey, effective, cancellationToken);
            var pending = check switch
            {
                bool reached => !reached,
                StorageFailure => false,
            };
            if (!pending)
            {
                return check switch
                {
                    bool => new BookmarkReached(databaseKey),
                    StorageFailure failure => failure,
                };
            }

            var remaining = _config.BookmarkWaitTimeout - _timeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return new BookmarkTimedOut(databaseKey, bookmark);
            }

            targetedPull ??= StartTargetedPull(databaseKey, bookmark, cancellationToken);
            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(remaining, _timeProvider, delayCancellation.Token);
            if (targetedPull.IsCompleted)
            {
                await Task.WhenAny(pulse, delay);
            }
            else
            {
                await Task.WhenAny(pulse, delay, targetedPull);
            }

            await delayCancellation.CancelAsync();
        }

        return new BookmarkTimedOut(databaseKey, bookmark);
    }

    public async ValueTask<ReplicationStatusResponse> GetStatusAsync(CancellationToken cancellationToken)
    {
        var summaries = new List<DatabaseReplicationSummary>();
        _active.Touch(SystemStore.SystemDb);
        foreach (var databaseKey in _active.Snapshot())
        {
            if (!IsReplicableDatabaseKey(databaseKey) || IsLocallyCold(databaseKey) || !_engine.DatabaseExists(databaseKey))
            {
                continue;
            }

            var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
            var item = summary switch
            {
                DatabaseReplicationSummary found => found,
                StorageFailure => null,
            };
            if (item is not null)
            {
                summaries.Add(item);
            }
        }

        return new ReplicationStatusResponse(
            _config.NodeId,
            _config.Region,
            _engine.Clock.Current(),
            _discovery.GetSyncStates(),
            summaries);
    }

    private void OnLocalCommit(CommittedOpBatch batch)
    {
        if (batch.Entries.Count == 0 || !IsReplicableDatabaseKey(batch.DatabaseKey))
        {
            return;
        }

        var last = batch.Entries[0];
        for (var i = 1; i < batch.Entries.Count; i++)
        {
            if (batch.Entries[i].Seq > last.Seq)
            {
                last = batch.Entries[i];
            }
        }

        _active.Touch(batch.DatabaseKey);
        _currentSlot.Value?.Record(batch.DatabaseKey, new CausalBookmark(last.OriginNode, last.Seq, last.Hlc));
        Pulse(batch.DatabaseKey);
        if (!_outbound.Writer.TryWrite(batch))
        {
            var dropped = Interlocked.Increment(ref _droppedOutboundBatches);
            LogOutboundDropped(_logger, batch.Entries.Count, batch.DatabaseKey, dropped);
        }
    }

    private async ValueTask<ReplicationPushRequest> BuildPushRequestAsync(
        string databaseKey,
        List<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        var minSeq = long.MaxValue;
        var maxSeq = 0L;
        for (var i = 0; i < entries.Count; i++)
        {
            minSeq = Math.Min(minSeq, entries[i].Seq);
            maxSeq = Math.Max(maxSeq, entries[i].Seq);
        }

        long afterSeq;
        lock (_pushedLock)
        {
            afterSeq = _lastPushedSeq.TryGetValue(databaseKey, out var last) ? Math.Min(last, minSeq - 1) : minSeq - 1;
            _lastPushedSeq[databaseKey] = Math.Max(last, maxSeq);
        }

        var request = new ReplicationPushRequest(_config.NodeId, databaseKey, entries)
        {
            RestoreEpoch = await LocalRestoreEpochAsync(databaseKey, cancellationToken),
        };
        if (afterSeq < 0 || maxSeq <= afterSeq)
        {
            return request;
        }

        var skips = await _engine.ReadForeignOpsAsync(databaseKey, afterSeq, maxSeq, MaxPushSkips, cancellationToken);
        return skips switch
        {
            IReadOnlyList<OpLogSkip> { Count: > 0 } found => request with { Skipped = found },
            IReadOnlyList<OpLogSkip> => request,
            StorageFailure => request,
        };
    }

    private async ValueTask<ApplyRemoteBatchOutcome> CompleteApplyAsync(
        string databaseKey,
        bool isSystem,
        ApplyRemoteBatchResult result,
        PendingBlobDeletes pendingDeletes,
        string? sourcePeerNode,
        CancellationToken cancellationToken)
    {
        if (isSystem && result.AppliedEntries.Count > 0)
        {
            var fetched = await _blobSync.FetchAppliedObjectsAsync(result.AppliedEntries, sourcePeerNode, cancellationToken);
            if (!fetched)
            {
                Volatile.Write(ref _blobHealRequested, 1);
            }

            var appliedOpIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < result.AppliedEntries.Count; i++)
            {
                appliedOpIds.Add(result.AppliedEntries[i].OpId);
            }

            _blobSync.ApplyDeletes(pendingDeletes, appliedOpIds);
        }

        Pulse(databaseKey);
        return result;
    }

    private async ValueTask<ApplyRemoteBatchOutcome> CompletePartialAsync(
        string databaseKey,
        bool isSystem,
        ApplyRemoteBatchPartial partial,
        PendingBlobDeletes pendingDeletes,
        string? sourcePeerNode,
        CancellationToken cancellationToken)
    {
        await CompleteApplyAsync(databaseKey, isSystem, partial.Applied, pendingDeletes, sourcePeerNode, cancellationToken);
        return partial;
    }

    private async ValueTask PushToPeersAsync(ReplicationPushRequest request, CancellationToken cancellationToken)
    {
        var peers = _discovery.GetPeers();
        var targets = new List<PeerDescriptor>(peers.Count);
        for (var i = 0; i < peers.Count; i++)
        {
            if (_discovery.IsReachable(peers[i].Node))
            {
                targets.Add(peers[i]);
            }
        }

        if (targets.Count == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
            async (peer, token) =>
            {
                var pushed = await _client.PushOpsAsync(peer, request, token);
                var error = pushed switch
                {
                    ReplicationPushResponse => null,
                    PeerUnreachable unreachable => unreachable.Reason,
                    PeerRejected rejected => Describe(rejected),
                };
                _discovery.Record(peer.Node, error);
            });
    }

    private async ValueTask RunAntiEntropyRoundAsync(CancellationToken cancellationToken)
    {
        var peers = _discovery.GetPeers();
        if (peers.Count == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            peers,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
            async (peer, token) => await SyncPeerAsync(peer, token));
    }

    private async ValueTask SyncPeerAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var status = await _client.GetStatusAsync(peer, cancellationToken);
        var databases = status switch
        {
            ReplicationStatusResponse response => OrderDatabases(response.Databases),
            PeerUnreachable unreachable => RecordFailure(peer, unreachable.Reason),
            PeerRejected rejected => RecordFailure(peer, Describe(rejected)),
        };

        if (databases is null)
        {
            return;
        }

        _discovery.Record(peer.Node, null);
        for (var i = 0; i < databases.Count; i++)
        {
            await SyncDatabaseFromPeerAsync(peer, databases[i], cancellationToken);
        }
    }

    private List<DatabaseReplicationSummary>? RecordFailure(PeerDescriptor peer, string error)
    {
        _discovery.Record(peer.Node, error);
        return null;
    }

    private static List<DatabaseReplicationSummary> OrderDatabases(IReadOnlyList<DatabaseReplicationSummary> databases)
    {
        var ordered = new List<DatabaseReplicationSummary>(databases.Count);
        for (var i = 0; i < databases.Count; i++)
        {
            if (databases[i].DatabaseKey == SystemStore.SystemDb)
            {
                ordered.Add(databases[i]);
            }
        }

        var tenants = new List<DatabaseReplicationSummary>(databases.Count);
        for (var i = 0; i < databases.Count; i++)
        {
            if (databases[i].DatabaseKey != SystemStore.SystemDb && IsReplicableDatabaseKey(databases[i].DatabaseKey))
            {
                tenants.Add(databases[i]);
            }
        }

        tenants.Sort(static (a, b) => string.CompareOrdinal(a.DatabaseKey, b.DatabaseKey));
        ordered.AddRange(tenants);
        return ordered;
    }

    private static CausalBookmark EffectiveBookmark(CausalBookmark bookmark, Task<long>? targetedPull) =>
        targetedPull is { IsCompletedSuccessfully: true } done && done.Result >= 0 && done.Result < bookmark.Hlc
            ? bookmark with { Hlc = done.Result }
            : bookmark;

    private Task<long> StartTargetedPull(string databaseKey, CausalBookmark bookmark, CancellationToken cancellationToken)
    {
        if (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
            || _discovery.Find(bookmark.OriginNode) is not { } peer)
        {
            return Task.FromResult(-1L);
        }

        return TargetedPullAsync(peer, databaseKey, cancellationToken);
    }

    private async Task<long> TargetedPullAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var system = await PullDatabaseAsync(peer, SystemStore.SystemDb, highWaterHint: -1, cancellationToken);
        if (databaseKey == SystemStore.SystemDb)
        {
            return system.CaughtUp ? system.OriginMaxHlc : -1;
        }

        var target = await PullDatabaseAsync(peer, databaseKey, highWaterHint: -1, cancellationToken);
        return system.CaughtUp && target.CaughtUp ? target.OriginMaxHlc : -1;
    }

    private async ValueTask<PullResult> PullDatabaseAsync(
        PeerDescriptor peer,
        string databaseKey,
        long highWaterHint,
        CancellationToken cancellationToken)
    {
        await using var lease = await _pullGates.AcquireAsync($"{peer.Node}\n{databaseKey}", cancellationToken);
        return await PullDatabaseLockedAsync(peer, databaseKey, highWaterHint, cancellationToken);
    }

    private async ValueTask<PullResult> PullDatabaseLockedAsync(
        PeerDescriptor peer,
        string databaseKey,
        long highWaterHint,
        CancellationToken cancellationToken)
    {
        var cursorOutcome = await _engine.GetPeerCursorAsync(databaseKey, peer.Node, cancellationToken);
        var since = cursorOutcome switch
        {
            long cursor => cursor,
            StorageFailure => -1L,
        };

        if (since < 0)
        {
            return PullResult.Failed;
        }

        if (highWaterHint >= 0 && since >= highWaterHint)
        {
            return new PullResult(true, -1);
        }

        if (since == 0 && highWaterHint > _config.SnapshotBootstrapThreshold)
        {
            since = await BootstrapIfNeverSyncedAsync(peer, databaseKey, cancellationToken);
            if (since < 0)
            {
                return PullResult.Failed;
            }
        }

        for (var round = 0; round < MaxPullRoundsPerSync; round++)
        {
            var pulled = await _client.PullOpsAsync(peer, databaseKey, since, _config.PullBatchSize, cancellationToken);
            var step = pulled switch
            {
                ReplicationPullResponse response => await ApplyPulledAsync(peer, databaseKey, since, response, cancellationToken),
                PeerUnreachable unreachable => StopPulling(peer, since, unreachable.Reason),
                PeerRejected rejected => StopPulling(peer, since, Describe(rejected)),
            };

            if (!step.Continue)
            {
                return new PullResult(step.CaughtUp, step.CaughtUp ? step.OriginMaxHlc : -1);
            }

            since = step.NextSince;
        }

        return PullResult.Failed;
    }

    private async ValueTask<PullStep> ApplyPulledAsync(
        PeerDescriptor peer,
        string databaseKey,
        long since,
        ReplicationPullResponse response,
        CancellationToken cancellationToken)
    {
        _discovery.Record(peer.Node, null);
        if (response.RestoreEpoch < await LocalRestoreEpochAsync(databaseKey, cancellationToken))
        {
            return new PullStep(since, Continue: false, CaughtUp: false, -1);
        }

        if (response.Entries.Count == 0)
        {
            return new PullStep(since, Continue: false, CaughtUp: !response.HasMore, response.OriginMaxHlc ?? -1);
        }

        var applied = await ApplyIncomingBatchAsync(databaseKey, response.Entries, peer.Node, PeerCursorAdvance.ToLastProcessed, null, cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult result => new PullStep(
                Math.Max(since, result.LastProcessedSourceSeq),
                Continue: response.HasMore && result.DeferredCount == 0 && result.LastProcessedSourceSeq > since,
                CaughtUp: !response.HasMore && result.DeferredCount == 0,
                response.OriginMaxHlc ?? -1),
            ApplyRemoteBatchPartial => new PullStep(since, Continue: false, CaughtUp: false, -1),
            StorageFailure => new PullStep(since, Continue: false, CaughtUp: false, -1),
        };
    }

    private PullStep StopPulling(PeerDescriptor peer, long since, string error)
    {
        _discovery.Record(peer.Node, error);
        return new PullStep(since, Continue: false, CaughtUp: false, -1);
    }

    private async ValueTask<long> BootstrapIfNeverSyncedAsync(
        PeerDescriptor peer,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        await using var lease = await _bootstrapGates.AcquireAsync(databaseKey, cancellationToken);
        if (!await HasNeverSyncedAsync(databaseKey, cancellationToken))
        {
            var cursor = await _engine.GetPeerCursorAsync(databaseKey, peer.Node, cancellationToken);
            return cursor switch
            {
                long value => value,
                StorageFailure => -1L,
            };
        }

        return await BootstrapFromSnapshotAsync(peer, databaseKey, cancellationToken);
    }

    private async ValueTask<bool> HasNeverSyncedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => found.LastSeq == 0 && found.PeerCursors.All(static cursor => cursor.LastSeq == 0),
            StorageFailure => false,
        };
    }

    private async ValueTask<long> BootstrapFromSnapshotAsync(
        PeerDescriptor peer,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(_config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid()}.snapshot");
        var downloaded = await _client.DownloadSnapshotAsync(peer, databaseKey, tempPath, cancellationToken);
        return downloaded switch
        {
            SnapshotDownloaded file => await ImportSnapshotAsync(peer, databaseKey, file, cancellationToken),
            PeerUnreachable unreachable => StopBootstrap(peer, unreachable.Reason),
            PeerRejected rejected => StopBootstrap(peer, Describe(rejected)),
        };
    }

    private async ValueTask<long> ImportSnapshotAsync(PeerDescriptor peer, string databaseKey, SnapshotDownloaded file, CancellationToken cancellationToken)
    {
        var imported = await _engine.ImportSnapshotAsync(databaseKey, file.FilePath, peer.Node, cancellationToken);
        PeerHttpClient.DiscardFile(file.FilePath);
        var since = imported switch
        {
            SnapshotImported ok => ok.LastSeq,
            SnapshotImportRejected => 0L,
            StorageFailure => -1L,
        };

        if (since < 0)
        {
            _discovery.Record(peer.Node, $"Snapshot import of {databaseKey} failed.");
            return since;
        }

        if (databaseKey == SystemStore.SystemDb && since > 0)
        {
            await SyncMissingBlobsFromPeersAsync(cancellationToken);
        }

        Pulse(databaseKey);
        return since;
    }

    private long StopBootstrap(PeerDescriptor peer, string error)
    {
        _discovery.Record(peer.Node, error);
        return -1;
    }

    private Task RegisterPulse(string databaseKey)
    {
        lock (_gate)
        {
            if (!_pulses.TryGetValue(databaseKey, out var pulse))
            {
                pulse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _pulses[databaseKey] = pulse;
            }

            return pulse.Task;
        }
    }

    private void Pulse(string databaseKey)
    {
        TaskCompletionSource? pulse;
        lock (_gate)
        {
            _pulses.Remove(databaseKey, out pulse);
        }

        pulse?.TrySetResult();
    }

    private static string Describe(PeerRejected rejected) =>
        rejected.StatusCode == 0 ? rejected.Reason : $"HTTP {rejected.StatusCode}: {rejected.Reason}";

    [LoggerMessage(EventId = 7110, Level = LogLevel.Warning, Message = "Replication outbound queue full; dropped push of {Count} op(s) for {DatabaseKey} (total dropped {Dropped}); anti-entropy will deliver them")]
    private static partial void LogOutboundDropped(ILogger logger, int count, string databaseKey, long dropped);

    private readonly record struct PullStep(long NextSince, bool Continue, bool CaughtUp, long OriginMaxHlc);

    private readonly record struct PullResult(bool CaughtUp, long OriginMaxHlc)
    {
        public static PullResult Failed => new(false, -1);
    }
}
