using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct BookmarkReached(string DatabaseKey);

public readonly record struct BookmarkTimedOut(string DatabaseKey, CausalBookmark Bookmark);

public readonly union BookmarkWaitOutcome(BookmarkReached, BookmarkTimedOut, StorageFailure);

public readonly record struct LocalColdDatabase(string DatabaseKey, long RestoreEpoch);

public readonly record struct LocalNotCold(string DatabaseKey);

public readonly union LocalColdOutcome(LocalColdDatabase, LocalNotCold, StorageFailure);

public readonly record struct RestoreEpochView(string DatabaseKey, long LocalApplied, long Authoritative, bool LocallyCold)
{
    public bool AwaitingAdoption => Authoritative > LocalApplied;
}

public readonly union RestoreEpochViewOutcome(RestoreEpochView, StorageFailure);

public sealed partial class ReplicationCoordinator : IDisposable
{
    private const int OutboundCapacity = 4096;
    private const int MaxCoalescedEntries = 1024;
    private const int MaxPullRoundsPerSync = 64;
    private const int MaxPeerParallelism = 8;
    private const int BlobHealEveryTicks = 15;
    private const int MaxPushSkips = 4096;
    private const int HlcLogicalBits = 16;

    private static readonly TimeSpan MaxBookmarkSkew = TimeSpan.FromSeconds(5);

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
    private readonly Dictionary<string, PulseSlot> _pulses = new(StringComparer.Ordinal);
    private readonly KeyedGatePool _pullGates = new();
    private readonly KeyedGatePool _bootstrapGates = new();
    private readonly ActiveDatabaseSet _active;
    private readonly IDisposable[] _subscriptions;
    private readonly Lock _pushedLock = new();
    private Func<string, CancellationToken, ValueTask<LocalColdOutcome>>? _coldChecker;
    private Func<string, CancellationToken, ValueTask<PeerCursorOutcome>>? _restoreEpochChecker;
    private Func<string, CancellationToken, ValueTask>? _restoreAdoptedListener;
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

    public int PulseCount
    {
        get
        {
            lock (_gate)
            {
                return _pulses.Count;
            }
        }
    }

    public int PushCursorCount
    {
        get
        {
            lock (_pushedLock)
            {
                return _lastPushedSeq.Count;
            }
        }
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
            if (system is { Count: > 0 } && await BuildPushRequestAsync(SystemStore.SystemDb, system, cancellationToken) is { } systemRequest)
            {
                await PushToPeersAsync(systemRequest, cancellationToken);
            }

            foreach (var (databaseKey, entries) in pending)
            {
                if (entries.Count > 0 && await BuildPushRequestAsync(databaseKey, entries, cancellationToken) is { } request)
                {
                    await PushToPeersAsync(request, cancellationToken);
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
            var registration = RegisterPulse(databaseKey);
            try
            {
                var waited = await WaitRoundAsync(databaseKey, bookmark, registration.Task, started, targetedPull, cancellationToken);
                if (waited.Outcome is { } done)
                {
                    return done;
                }

                targetedPull = waited.TargetedPull;
            }
            finally
            {
                ReleasePulse(databaseKey, registration);
            }
        }

        return new BookmarkTimedOut(databaseKey, bookmark);
    }

    private readonly record struct WaitRound(BookmarkWaitOutcome? Outcome, Task<long>? TargetedPull);

    private async ValueTask<WaitRound> WaitRoundAsync(
        string databaseKey,
        CausalBookmark bookmark,
        Task pulse,
        long started,
        Task<long>? targetedPull,
        CancellationToken cancellationToken)
    {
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
            return new WaitRound(
                check switch
                {
                    bool => new BookmarkReached(databaseKey),
                    StorageFailure failure => failure,
                },
                targetedPull);
        }

        var remaining = _config.BookmarkWaitTimeout - _timeProvider.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero)
        {
            return new WaitRound(new BookmarkTimedOut(databaseKey, bookmark), targetedPull);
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
        return new WaitRound(null, targetedPull);
    }

    public async ValueTask<ReplicationStatusResponse> GetStatusAsync(CancellationToken cancellationToken)
    {
        var summaries = new List<DatabaseReplicationSummary>();
        _active.Touch(SystemStore.SystemDb);
        var expired = new List<string>();
        var active = _active.Snapshot(expired);
        ForgetPushCursors(expired);
        foreach (var databaseKey in active)
        {
            if (!IsReplicableDatabaseKey(databaseKey) || !_engine.DatabaseExists(databaseKey))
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
            summaries)
        {
            Waiters = new ReplicationWaiterSummary(PulseCount, PushCursorCount),
        };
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

    private async ValueTask<ReplicationPushRequest?> BuildPushRequestAsync(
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

        var localEpoch = await _engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
        var appliedEpoch = localEpoch switch
        {
            long epoch => epoch,
            StorageFailure => -1L,
        };
        if (appliedEpoch < 0)
        {
            return null;
        }

        var request = new ReplicationPushRequest(_config.NodeId, databaseKey, entries)
        {
            RestoreEpoch = appliedEpoch,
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
                    PeerRejected { StatusCode: StatusCodes.Status409Conflict } => null,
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

    private PulseSlot RegisterPulse(string databaseKey)
    {
        lock (_gate)
        {
            if (!_pulses.TryGetValue(databaseKey, out var pulse))
            {
                pulse = new PulseSlot();
                _pulses[databaseKey] = pulse;
            }

            pulse.Waiters++;
            return pulse;
        }
    }

    private void ReleasePulse(string databaseKey, PulseSlot pulse)
    {
        lock (_gate)
        {
            pulse.Waiters--;
            if (pulse.Waiters <= 0 && _pulses.TryGetValue(databaseKey, out var current) && ReferenceEquals(current, pulse))
            {
                _pulses.Remove(databaseKey);
            }
        }
    }

    private void Pulse(string databaseKey)
    {
        PulseSlot? pulse;
        lock (_gate)
        {
            _pulses.Remove(databaseKey, out pulse);
        }

        pulse?.Completion.TrySetResult();
    }

    private void ForgetPushCursors(List<string> databaseKeys)
    {
        if (databaseKeys.Count == 0)
        {
            return;
        }

        lock (_pushedLock)
        {
            for (var i = 0; i < databaseKeys.Count; i++)
            {
                _lastPushedSeq.Remove(databaseKeys[i]);
            }
        }
    }

    private sealed class PulseSlot
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Task => Completion.Task;

        public int Waiters { get; set; }
    }

    private static string Describe(PeerRejected rejected) =>
        rejected.StatusCode == 0 ? rejected.Reason : $"HTTP {rejected.StatusCode}: {rejected.Reason}";

    [LoggerMessage(EventId = 7110, Level = LogLevel.Warning, Message = "Replication outbound queue full; dropped push of {Count} op(s) for {DatabaseKey} (total dropped {Dropped}); anti-entropy will deliver them")]
    private static partial void LogOutboundDropped(ILogger logger, int count, string databaseKey, long dropped);
}
