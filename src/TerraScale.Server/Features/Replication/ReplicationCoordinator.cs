using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct BookmarkReached(string DatabaseKey);

public readonly record struct BookmarkTimedOut(string DatabaseKey, CausalBookmark Bookmark);

public readonly union BookmarkWaitOutcome(BookmarkReached, BookmarkTimedOut, StorageFailure);

public sealed class ReplicationCoordinator
{
    private const int OutboundCapacity = 4096;
    private const int MaxCoalescedEntries = 1024;
    private const int MaxPullRoundsPerSync = 64;
    private const int MaxPeerParallelism = 8;
    private const int BlobHealEveryTicks = 15;

    private readonly DocumentEngine _engine;
    private readonly ReplicationConfig _config;
    private readonly PeerDiscovery _discovery;
    private readonly PeerHttpClient _client;
    private readonly ReplicatedBlobSync _blobSync;
    private readonly TimeProvider _timeProvider;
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
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _pullGates = new(StringComparer.Ordinal);
    private int _blobHealRequested = 1;

    public ReplicationCoordinator(
        DocumentEngine engine,
        ReplicationConfig config,
        PeerDiscovery discovery,
        PeerHttpClient client,
        ReplicatedBlobSync blobSync,
        TimeProvider timeProvider)
    {
        _engine = engine;
        _config = config;
        _discovery = discovery;
        _client = client;
        _blobSync = blobSync;
        _timeProvider = timeProvider;
        engine.SetOnLocalCommit(OnLocalCommit);
    }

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
                await PushToPeersAsync(new ReplicationPushRequest(_config.NodeId, SystemStore.SystemDb, system), cancellationToken);
            }

            foreach (var (databaseKey, entries) in pending)
            {
                if (entries.Count > 0)
                {
                    await PushToPeersAsync(new ReplicationPushRequest(_config.NodeId, databaseKey, entries), cancellationToken);
                }
            }
        }
    }

    public async Task AntiEntropyLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_config.AntiEntropyInterval, _timeProvider);
        var tick = 0L;
        do
        {
            await RunAntiEntropyRoundAsync(cancellationToken);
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
        CancellationToken cancellationToken)
    {
        var isSystem = databaseKey == SystemStore.SystemDb;
        var pendingDeletes = isSystem
            ? await _blobSync.CollectPendingDeletesAsync(entries, cancellationToken)
            : PendingBlobDeletes.None;
        var outcome = await _engine.ApplyRemoteBatchAsync(databaseKey, entries, sourcePeerNode, cancellationToken);
        return outcome switch
        {
            ApplyRemoteBatchResult result => await CompleteApplyAsync(databaseKey, isSystem, result, pendingDeletes, sourcePeerNode, cancellationToken),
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
        Task<bool>? targetedPull = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var pulse = RegisterPulse(databaseKey);
            var check = await _engine.HasReachedBookmarkAsync(databaseKey, bookmark, cancellationToken);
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

            if (targetedPull is { IsCompletedSuccessfully: true } completed && await completed)
            {
                return new BookmarkReached(databaseKey);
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
        foreach (var databaseKey in _engine.ListDatabaseKeys())
        {
            if (!IsReplicableDatabaseKey(databaseKey))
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

        _currentSlot.Value?.Record(batch.DatabaseKey, new CausalBookmark(last.OriginNode, last.Seq, last.Hlc));
        Pulse(batch.DatabaseKey);
        _ = _outbound.Writer.TryWrite(batch);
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
            await PullDatabaseAsync(peer, databases[i].DatabaseKey, databases[i].LastSeq, cancellationToken);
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

    private Task<bool> StartTargetedPull(string databaseKey, CausalBookmark bookmark, CancellationToken cancellationToken)
    {
        if (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
            || _discovery.Find(bookmark.OriginNode) is not { } peer)
        {
            return Task.FromResult(false);
        }

        return TargetedPullAsync(peer, databaseKey, cancellationToken);
    }

    private async Task<bool> TargetedPullAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var systemCaughtUp = await PullDatabaseAsync(peer, SystemStore.SystemDb, highWaterHint: -1, cancellationToken);
        if (databaseKey == SystemStore.SystemDb)
        {
            return systemCaughtUp;
        }

        var targetCaughtUp = await PullDatabaseAsync(peer, databaseKey, highWaterHint: -1, cancellationToken);
        return systemCaughtUp && targetCaughtUp;
    }

    private async ValueTask<bool> PullDatabaseAsync(
        PeerDescriptor peer,
        string databaseKey,
        long highWaterHint,
        CancellationToken cancellationToken)
    {
        var gate = _pullGates.GetOrAdd($"{peer.Node}\n{databaseKey}", static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await PullDatabaseLockedAsync(peer, databaseKey, highWaterHint, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<bool> PullDatabaseLockedAsync(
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
            return false;
        }

        if (highWaterHint >= 0 && since >= highWaterHint)
        {
            return true;
        }

        if (since == 0
            && highWaterHint > _config.SnapshotBootstrapThreshold
            && await HasNeverSyncedAsync(databaseKey, cancellationToken))
        {
            since = await BootstrapFromSnapshotAsync(peer, databaseKey, cancellationToken);
            if (since < 0)
            {
                return false;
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
                return step.CaughtUp;
            }

            since = step.NextSince;
        }

        return false;
    }

    private async ValueTask<PullStep> ApplyPulledAsync(
        PeerDescriptor peer,
        string databaseKey,
        long since,
        ReplicationPullResponse response,
        CancellationToken cancellationToken)
    {
        _discovery.Record(peer.Node, null);
        if (response.Entries.Count == 0)
        {
            return new PullStep(since, Continue: false, CaughtUp: !response.HasMore);
        }

        var applied = await ApplyIncomingBatchAsync(databaseKey, response.Entries, peer.Node, cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult result => new PullStep(
                Math.Max(since, result.LastProcessedSourceSeq),
                Continue: response.HasMore && result.DeferredCount == 0 && result.LastProcessedSourceSeq > since,
                CaughtUp: !response.HasMore && result.DeferredCount == 0),
            StorageFailure => new PullStep(since, Continue: false, CaughtUp: false),
        };
    }

    private PullStep StopPulling(PeerDescriptor peer, long since, string error)
    {
        _discovery.Record(peer.Node, error);
        return new PullStep(since, Continue: false, CaughtUp: false);
    }

    private async ValueTask<bool> HasNeverSyncedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => found.PeerCursors.All(static cursor => cursor.LastSeq == 0),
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
            SnapshotDownloaded file => await ImportSnapshotAsync(databaseKey, file, cancellationToken),
            PeerUnreachable unreachable => StopBootstrap(peer, unreachable.Reason),
            PeerRejected rejected => StopBootstrap(peer, Describe(rejected)),
        };
    }

    private async ValueTask<long> ImportSnapshotAsync(string databaseKey, SnapshotDownloaded file, CancellationToken cancellationToken)
    {
        var imported = await _engine.ImportSnapshotAsync(databaseKey, file.FilePath, cancellationToken);
        PeerHttpClient.DiscardFile(file.FilePath);
        var since = imported switch
        {
            SnapshotImported ok => ok.LastSeq,
            StorageFailure => 0L,
        };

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

    private readonly record struct PullStep(long NextSince, bool Continue, bool CaughtUp);
}
