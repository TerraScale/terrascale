using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct BookmarkReached(string DatabaseKey);

public readonly record struct BookmarkTimedOut(string DatabaseKey, CausalBookmark Bookmark);

public readonly union BookmarkWaitOutcome(BookmarkReached, BookmarkTimedOut, StorageFailure);

public readonly record struct LocalColdDatabase(string DatabaseKey, long RestoreEpoch, long LastSeq, long MaxHlc);

public readonly record struct LocalNotCold(string DatabaseKey);

public readonly union LocalColdOutcome(LocalColdDatabase, LocalNotCold, StorageFailure);

public readonly record struct RestoreEpochView(string DatabaseKey, long LocalApplied, long Authoritative, bool LocallyCold, bool PendingTieBreak = false)
{
    public bool AwaitingAdoption => Authoritative > LocalApplied || PendingTieBreak;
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
    private static readonly TimeSpan PushArrivalGrace = TimeSpan.FromMilliseconds(4);

    private readonly DocumentEngine _engine;
    private readonly ReplicationConfig _config;
    private readonly PeerDiscovery _discovery;
    private readonly PeerHttpClient _client;
    private readonly ReplicatedBlobSync _blobSync;
    private readonly TimeProvider _timeProvider;
    private readonly OpLogCompactionReport _opLogReport;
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
    private readonly ReplicationChangeIndex _index;
    private readonly IDisposable[] _subscriptions;
    private readonly Lock _pushedLock = new();
    private Func<string, CancellationToken, ValueTask<LocalColdOutcome>>? _coldChecker;
    private Func<string, CancellationToken, ValueTask<PeerCursorOutcome>>? _restoreEpochChecker;
    private Func<string, CancellationToken, ValueTask>? _restoreAdoptedListener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _pushLoopDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _seeded;
    private int _blobHealRequested = 1;
    private int _draining;
    private long _droppedOutboundBatches;

    public ReplicationCoordinator(
        DocumentEngine engine,
        ReplicationConfig config,
        PeerDiscovery discovery,
        PeerHttpClient client,
        ReplicatedBlobSync blobSync,
        OpLogCompactionReport opLogReport,
        TimeProvider timeProvider,
        ILogger<ReplicationCoordinator> logger)
    {
        _engine = engine;
        _opLogReport = opLogReport;
        _config = config;
        _discovery = discovery;
        _client = client;
        _blobSync = blobSync;
        _timeProvider = timeProvider;
        _logger = logger;
        _active = new ActiveDatabaseSet(timeProvider, config.ActiveRetention);
        _index = new ReplicationChangeIndex(config.StateDirectory, config.TempDirectory, logger);
        _uncleanStart = EnterUnverified(engine);
        _unfinished = new UnfinishedCopies(config.StateDirectory, timeProvider.GetUtcNow());
        OpLogHolds = new OpLogHolds(config.StateDirectory, timeProvider);
        AccountForLedger();
        _index.OnBehindCleared(databaseKey => _failing.TryRemove(databaseKey, out _));
        _index.OnOriginsWanted(RequestOrigins);
        _active.Touch(SystemStore.SystemDb);
        _subscriptions =
        [
            engine.AddLocalCommitListener(OnLocalCommit),
            engine.AddRemoteApplyListener(OnRemoteApplied),
            engine.AddDatabaseOpenedListener(OnDatabaseOpened),
            engine.AddDatabaseDeletedListener(OnDatabaseDeleted),
            engine.AddDatabaseRestoredListener(OnDatabaseRestored),
        ];
        _blobSync.FileCatalog.SetBookmarkListeners(OnLocalFileCommit, OnRemoteFileApplied);
    }

    public OpLogHolds OpLogHolds { get; }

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
            var pending = new Dictionary<(string DatabaseKey, long RestoreEpoch), List<OpLogEntry>>();
            var drained = 0;
            while (drained < MaxCoalescedEntries && reader.TryRead(out var batch))
            {
                if (!pending.TryGetValue((batch.DatabaseKey, batch.RestoreEpoch), out var entries))
                {
                    entries = [];
                    pending[(batch.DatabaseKey, batch.RestoreEpoch)] = entries;
                }

                entries.AddRange(batch.Entries);
                drained += batch.Entries.Count;
            }

            var system = pending.Remove((SystemStore.SystemDb, 0L), out var systemEntries) ? systemEntries : null;
            if (system is { Count: > 0 } && await BuildPushRequestAsync(SystemStore.SystemDb, 0L, system, cancellationToken) is { } systemRequest)
            {
                await PushToPeersAsync(systemRequest, cancellationToken);
            }

            foreach (var ((databaseKey, restoreEpoch), entries) in pending)
            {
                if (entries.Count > 0 && await BuildPushRequestAsync(databaseKey, restoreEpoch, entries, cancellationToken) is { } request)
                {
                    await PushToPeersAsync(request, cancellationToken);
                }
            }
        }

        _pushLoopDrained.TrySetResult();
    }

    public void Dispose()
    {
        _blobSync.FileCatalog.SetBookmarkListeners(null, null);
        for (var i = 0; i < _subscriptions.Length; i++)
        {
            _subscriptions[i].Dispose();
        }

        _shutdown.Cancel();
        _catchUpSlots.Dispose();
        _backgroundSlots.Dispose();
        _index.Dispose();
        _pullGates.Dispose();
        _bootstrapGates.Dispose();
        _shutdown.Dispose();
    }

    public async Task AntiEntropyLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_config.AntiEntropyInterval, _timeProvider);
        SeedActiveFromRecentFiles();
        await DetectFreshSystemAsync(cancellationToken);
        var tick = 0L;
        do
        {
            StartIndexRecovery();
            WarnUnverified();
            await RunAntiEntropyRoundAsync(probeDeparted: tick % BlobHealEveryTicks == 0, cancellationToken);
            await CheckAwaitingAdoptionsAsync(cancellationToken);
            await _index.FlushAsync(cancellationToken);
            var healDue = tick % BlobHealEveryTicks == 0;
            if (Interlocked.Exchange(ref _blobHealRequested, 0) == 1 || healDue)
            {
                await SyncMissingBlobsFromPeersAsync(cancellationToken);
            }

            tick++;
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    public ValueTask CloseIndexAsync(CancellationToken cancellationToken) => _index.CloseAsync(cancellationToken);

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
        long sourceRestoreEpoch,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip>? skipped,
        CancellationToken cancellationToken)
    {
        var isSystem = databaseKey == SystemStore.SystemDb;
        var collected = isSystem
            ? await _blobSync.CollectPendingDeletesAsync(entries, cancellationToken)
            : PendingBlobDeletes.None;
        if (collected is FileCatalogStorageError bridgeError)
        {
            return new StorageFailure(bridgeError.Message);
        }

        var pendingDeletes = collected switch
        {
            PendingBlobDeletes pending => pending,
            FileCatalogStorageError => PendingBlobDeletes.None,
        };

        var outcome = await _engine.ApplyRemoteBatchAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, skipped, cancellationToken);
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

        var isFiles = string.Equals(databaseKey, FileCatalogStore.BookmarkDatabaseKey, StringComparison.Ordinal);
        var started = _timeProvider.GetTimestamp();
        var waitedForPush = isFiles;
        TargetedPullLease? targeted = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var registration = RegisterPulse(databaseKey);
                try
                {
                    var effective = EffectiveBookmark(bookmark, targeted?.Task, _timeProvider);
                    CheckWatermarkOutcome check = effective.Hlc <= 0
                        ? true
                        : isFiles
                            ? await _blobSync.FileCatalog.HasReachedBookmarkAsync(effective, cancellationToken)
                            : await _engine.HasReachedBookmarkAsync(databaseKey, effective, cancellationToken);
                    BookmarkWaitOutcome? outcome = check switch
                    {
                        bool reached when reached => new BookmarkReached(databaseKey),
                        bool => null,
                        StorageFailure failure => failure,
                    };
                    if (outcome is { } done)
                    {
                        return done;
                    }

                    if (!string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
                        && _discovery.Find(bookmark.OriginNode) is null)
                    {
                        return new BookmarkTimedOut(databaseKey, bookmark);
                    }

                    var remaining = _config.BookmarkWaitTimeout - _timeProvider.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        return new BookmarkTimedOut(databaseKey, bookmark);
                    }

                    if (targeted is null
                        && !waitedForPush
                        && !string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
                        && _discovery.IsReachable(bookmark.OriginNode))
                    {
                        waitedForPush = true;
                        var grace = remaining < PushArrivalGrace ? remaining : PushArrivalGrace;
                        using var graceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var graceDelay = Task.Delay(grace, _timeProvider, graceCancellation.Token);
                        await Task.WhenAny(registration.Task, graceDelay);
                        await graceCancellation.CancelAsync();
                        continue;
                    }

                    targeted ??= AcquireTargetedPull(databaseKey, bookmark);
                    using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var delay = Task.Delay(remaining, _timeProvider, delayCancellation.Token);
                    if (targeted is { Task.IsCompleted: false } pending)
                    {
                        await Task.WhenAny(registration.Task, delay, pending.Task);
                    }
                    else
                    {
                        await Task.WhenAny(registration.Task, delay);
                    }

                    await delayCancellation.CancelAsync();
                }
                finally
                {
                    ReleasePulse(databaseKey, registration);
                }
            }

            return new BookmarkTimedOut(databaseKey, bookmark);
        }
        finally
        {
            targeted?.Dispose();
        }
    }

    public static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);

    public async Task<bool> DrainOutboundAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _draining, 1);
        _outbound.Writer.TryComplete();
        var finished = await Task.WhenAny(_pushLoopDrained.Task, Task.Delay(timeout, _timeProvider, cancellationToken));
        return ReferenceEquals(finished, _pushLoopDrained.Task);
    }

    private void OnLocalFileCommit(CausalBookmark bookmark)
    {
        _currentSlot.Value?.Record(FileCatalogStore.BookmarkDatabaseKey, bookmark);
        Pulse(FileCatalogStore.BookmarkDatabaseKey);
    }

    private void OnRemoteFileApplied() => Pulse(FileCatalogStore.BookmarkDatabaseKey);

    private async ValueTask<bool> SyncPeerFilesLockedAsync(PeerDescriptor peer, bool forceRefreshCursor, CancellationToken cancellationToken)
    {
        await using var lease = await _pullGates.AcquireAsync($"{peer.Node}\n{FileCatalogStore.BookmarkDatabaseKey}", cancellationToken);
        return await _blobSync.SyncPeerFilesAsync(peer, cancellationToken, forceRefreshCursor);
    }

    private void OnLocalCommit(CommittedOpBatch batch)
    {
        if (batch.Entries.Count == 0 || !IsReplicableDatabaseKey(batch.DatabaseKey))
        {
            return;
        }

        var last = batch.Entries[0];
        var maxHlc = last.Hlc;
        for (var i = 1; i < batch.Entries.Count; i++)
        {
            if (batch.Entries[i].Seq > last.Seq)
            {
                last = batch.Entries[i];
            }

            if (batch.Entries[i].Hlc > maxHlc)
            {
                maxHlc = batch.Entries[i].Hlc;
            }
        }

        _active.Touch(batch.DatabaseKey);
        if (IsTenantKey(batch.DatabaseKey))
        {
            _index.NoteChange(batch.DatabaseKey, batch.Entries);
        }
        else
        {
            NoteSystemSummary(last.Seq, maxHlc);
            InvalidateRegionsIfSystemChanged(batch.Entries);
        }

        _currentSlot.Value?.Record(batch.DatabaseKey, new CausalBookmark(last.OriginNode, last.Seq, last.Hlc));
        Pulse(batch.DatabaseKey);
        if (!_outbound.Writer.TryWrite(batch) && Volatile.Read(ref _draining) == 0)
        {
            var dropped = Interlocked.Increment(ref _droppedOutboundBatches);
            LogOutboundDropped(_logger, batch.Entries.Count, batch.DatabaseKey, dropped);
        }
    }

    private async ValueTask<ReplicationPushRequest?> BuildPushRequestAsync(
        string databaseKey,
        long committedEpoch,
        List<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        long appliedEpoch;
        if (_engine.HotCache.Peek(databaseKey) is { State: HotState.Hot } hotSlot)
        {
            appliedEpoch = hotSlot.RestoreEpoch;
        }
        else
        {
            var localEpoch = await _engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
            appliedEpoch = localEpoch switch
            {
                long epoch => epoch,
                StorageFailure => -1L,
            };
        }

        if (appliedEpoch != committedEpoch)
        {
            if (appliedEpoch >= 0)
            {
                RecordStaleEpochDrop(databaseKey, committedEpoch, appliedEpoch, entries.Count);
            }

            return null;
        }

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
            RestoreEpoch = committedEpoch,
        };
        if (afterSeq < 0 || maxSeq <= afterSeq || IsContiguousAfter(entries, afterSeq, maxSeq))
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

    private static bool IsContiguousAfter(List<OpLogEntry> entries, long afterSeq, long maxSeq)
    {
        var expected = maxSeq - afterSeq;
        if (expected <= 0 || entries.Count != expected)
        {
            return false;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Seq != afterSeq + 1 + i)
            {
                return false;
            }
        }

        return true;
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
            var appliedOpIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < result.AppliedEntries.Count; i++)
            {
                appliedOpIds.Add(result.AppliedEntries[i].OpId);
            }

            await _blobSync.ApplyDeletesAsync(pendingDeletes, appliedOpIds, cancellationToken);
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
        try
        {
            var peers = await FilterPeersForDatabaseAsync(request.DatabaseKey, _discovery.GetPeers(), cancellationToken);
            PeerDescriptor? singleTarget = null;
            List<PeerDescriptor>? multipleTargets = null;
            for (var i = 0; i < peers.Count; i++)
            {
                if (!_discovery.IsReachable(peers[i].Node))
                {
                    continue;
                }

                if (singleTarget is null && multipleTargets is null)
                {
                    singleTarget = peers[i];
                }
                else
                {
                    multipleTargets ??= [singleTarget!];
                    multipleTargets.Add(peers[i]);
                    singleTarget = null;
                }
            }

            if (singleTarget is { } only)
            {
                await PushToSinglePeerAsync(only, request, cancellationToken);
                return;
            }

            if (multipleTargets is null)
            {
                return;
            }

            await Parallel.ForEachAsync(
                multipleTargets,
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
                async (peer, token) => await PushToSinglePeerAsync(peer, request, token));
        }
        finally
        {
            SignalPushCompleted(request.DatabaseKey);
        }
    }

    private async ValueTask PushToSinglePeerAsync(PeerDescriptor peer, ReplicationPushRequest request, CancellationToken token)
    {
        var pushed = await _client.PushOpsAsync(peer, request, token);
        switch (pushed)
        {
            case ReplicationPushResponse:
                break;
            case PeerUnreachable unreachable:
                RecordUnreachable(unreachable);
                break;
            case PeerRejected { StatusCode: StatusCodes.Status409Conflict }:
                break;
            case PeerRejected rejected:
                RecordRejected(peer, rejected);
                break;
        }
    }

    private async ValueTask RunAntiEntropyRoundAsync(bool probeDeparted, CancellationToken cancellationToken)
    {
        var peers = CollectSyncTargets(probeDeparted);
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
        var response = status switch
        {
            ReplicationStatusResponse found => found,
            PeerUnreachable unreachable => RecordFailure(unreachable),
            PeerRejected rejected => RecordRejectedStatus(peer, rejected),
        };

        if (response is null)
        {
            if (status is PeerRejected { StatusCode: StatusCodes.Status403Forbidden })
            {
                _discovery.RecordSystemSyncFinished(peer.Node);
                SettleSystem(peer.Node, pulled: false);
                return;
            }

            await SyncPeerWithoutStatusAsync(peer, cancellationToken);
            return;
        }

        var databases = OrderDatabases(response.Databases);
        for (var i = 0; i < databases.Count; i++)
        {
            NoteOpLogHold(peer.Node, databases[i]);
            if (IsTenantKey(databases[i].DatabaseKey))
            {
                if (!await IsLocalRegionAllowedAsync(databases[i].DatabaseKey, cancellationToken))
                {
                    _index.RemoveBehind(databases[i].DatabaseKey, peer.Node);
                    continue;
                }

                if (SkipsStatusPull(peer.Node, databases[i]))
                {
                    continue;
                }
            }

            var converged = await SyncDatabaseFromPeerAsync(peer, databases[i], cancellationToken);
            if (string.Equals(databases[i].DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                _discovery.RecordSystemSyncFinished(peer.Node);
                SettleSystem(peer.Node, converged);
            }
        }

        _discovery.RecordSystemSyncFinished(peer.Node);
        await WalkPeerAsync(peer, response.Index, cancellationToken);
        if (response.Index is null)
        {
            NoteVerified(peer.Node);
        }

        if (!await SyncPeerFilesLockedAsync(peer, forceRefreshCursor: false, cancellationToken))
        {
            Volatile.Write(ref _blobHealRequested, 1);
        }
    }

    private async ValueTask SyncPeerWithoutStatusAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var mark = await ProbeIndexMarkAsync(peer, cancellationToken);
        if (mark is not null)
        {
            await WalkPeerAsync(peer, mark, cancellationToken);
        }

        var pulled = _discovery.IsReachable(peer.Node)
            && (await PullDatabaseAsync(peer, SystemStore.SystemDb, highWaterHint: -1, cancellationToken)).CaughtUp;
        _discovery.RecordSystemSyncFinished(peer.Node);
        SettleSystem(peer.Node, pulled);
    }

    private bool SkipsStatusPull(string node, DatabaseReplicationSummary remote)
    {
        var databaseKey = remote.DatabaseKey;
        if (!HoldsCopy(databaseKey))
        {
            _index.AddBehind(databaseKey, node);
            return true;
        }

        if (_index.Get(databaseKey) is not { Cold: false } mine
            || !InSyncWith(mine, node, ToRow(remote))
            || HasPendingTie(databaseKey, mine.RestoreEpoch))
        {
            return false;
        }

        _index.RemoveBehind(databaseKey, node);
        return true;
    }

    private ReplicationStatusResponse? RecordFailure(PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return null;
    }

    public bool IsFormerPeer(string node)
    {
        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (string.Equals(peers[i].Node, node, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return _index.GetPeer(node) is not null;
    }

    private void RecordUnreachable(PeerUnreachable unreachable) =>
        _discovery.RecordFailure(unreachable.PeerNode, unreachable.Reason, unreachable.StartedAt);

    private ReplicationStatusResponse? RecordRejectedStatus(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return null;
    }

    public static bool IsPeerFault(PeerRejected rejected) => rejected.StatusCode is 0 or >= 500;

    private void RecordRejected(PeerDescriptor peer, PeerRejected rejected)
    {
        if (IsPeerFault(rejected))
        {
            _discovery.RecordFailure(peer.Node, Describe(rejected), rejected.StartedAt);
        }
        else
        {
            _discovery.RecordLocalIssue(peer.Node, Describe(rejected));
        }
    }

    [LoggerMessage(EventId = 7110, Level = LogLevel.Warning, Message = "Replication outbound queue full; dropped push of {Count} op(s) for {DatabaseKey} (total dropped {Dropped}); anti-entropy will deliver them")]
    private static partial void LogOutboundDropped(ILogger logger, int count, string databaseKey, long dropped);
}
