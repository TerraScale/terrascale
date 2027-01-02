using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct ColdDatabaseState(string DatabaseKey, long LastSeq, long MaxHlc, long RestoreEpoch);

public readonly union ColdListOutcome(IReadOnlyList<ColdDatabaseState>, StorageFailure);

public sealed record PeerWalkView(string Node, string Region, bool Reachable, bool Supported, bool Complete, long Mark, int Behind, DateTimeOffset? DepartedAt);

public sealed record ConvergenceSummary(
    bool InitialSyncComplete,
    bool IndexReady,
    int BehindDatabases,
    int FailingDatabases,
    long BackupsSkipped,
    IReadOnlyList<PeerWalkView> Walks)
{
    public int UnfinishedCopies { get; init; }

    public int StalledDatabases { get; init; }

    public IReadOnlyList<string> UnverifiedPeers { get; init; } = [];

    public IReadOnlyList<string> PendingPlatformStores { get; init; } = [];
}

public sealed partial class ReplicationCoordinator
{
    public const int MaxIndexPage = 256;

    public const int ColdListPage = 1000;

    public static readonly TimeSpan DepartedPeerRetention = TimeSpan.FromDays(7);

    private const int MaxPagesPerTick = 64;

    private const int RecoveryReaders = 4;

    private readonly ConcurrentDictionary<string, PeerWalk> _walks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string DatabaseKey, string Node), RemoteProgress> _knownRemoteProgress = new();
    private readonly Lock _settleLock = new();
    private readonly HashSet<(string Node, string Store)> _platformSettled = [];
    private readonly HashSet<string> _platformPulled = new(StringComparer.Ordinal);
    private readonly HashSet<string> _platformNotFresh = new(StringComparer.Ordinal);
    private Func<string?, CancellationToken, ValueTask<ColdListOutcome>>? _coldLister;
    private int _initialSyncComplete;
    private int _catalogCurrent;
    private int _recoveryStarted;
    private long _systemSeq = -1;
    private long _systemMaxHlc;

    public bool InitialSyncComplete
    {
        get
        {
            if (Volatile.Read(ref _initialSyncComplete) == 1)
            {
                return true;
            }

            if (!_index.Ready)
            {
                return false;
            }

            var peers = _discovery.GetPeers();
            var stores = PlatformReplication.Stores;
            var fresh = false;
            lock (_settleLock)
            {
                for (var i = 0; i < peers.Count; i++)
                {
                    for (var s = 0; s < stores.Count; s++)
                    {
                        if (!_platformSettled.Contains((peers[i].Node, stores[s])))
                        {
                            return false;
                        }
                    }
                }

                for (var s = 0; s < stores.Count; s++)
                {
                    var storeFresh = !_platformNotFresh.Contains(stores[s]);
                    if (peers.Count > 0 && storeFresh && !_platformPulled.Contains(stores[s]))
                    {
                        return false;
                    }

                    fresh |= storeFresh;
                }
            }

            for (var i = 0; i < peers.Count; i++)
            {
                if (_discovery.IsReachable(peers[i].Node) && Walk(peers[i].Node).Supported && !WalkComplete(peers[i].Node))
                {
                    return false;
                }
            }

            if (fresh && PendingBehindCount() > 0)
            {
                return false;
            }

            Volatile.Write(ref _initialSyncComplete, 1);
            return true;
        }
    }

    public bool CatalogCurrent
    {
        get
        {
            if (Volatile.Read(ref _catalogCurrent) == 1)
            {
                return true;
            }

            var peers = _discovery.GetPeers();
            lock (_settleLock)
            {
                for (var i = 0; i < peers.Count; i++)
                {
                    if (!_platformSettled.Contains((peers[i].Node, SystemStore.SystemDb)))
                    {
                        return false;
                    }
                }
            }

            Volatile.Write(ref _catalogCurrent, 1);
            return true;
        }
    }

    public long? SystemSeq => Interlocked.Read(ref _systemSeq) is >= 0 and var seq ? seq : null;

    private void NoteSystemSeq(long seq)
    {
        var current = Interlocked.Read(ref _systemSeq);
        while (seq > current)
        {
            var observed = Interlocked.CompareExchange(ref _systemSeq, seq, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    private void NoteSystemSummary(long seq, long maxHlc)
    {
        NoteSystemSeq(seq);
        var current = Interlocked.Read(ref _systemMaxHlc);
        while (maxHlc > current)
        {
            var observed = Interlocked.CompareExchange(ref _systemMaxHlc, maxHlc, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    public void SetColdLister(Func<string?, CancellationToken, ValueTask<ColdListOutcome>>? lister) =>
        Volatile.Write(ref _coldLister, lister);

    public ConvergenceSummary GetConvergence()
    {
        var known = _index.Peers();
        var walks = new List<PeerWalkView>(known.Count);
        for (var i = 0; i < known.Count; i++)
        {
            var peer = known[i];
            walks.Add(new PeerWalkView(
                peer.Node,
                peer.Region,
                _discovery.IsReachable(peer.Node),
                Walk(peer.Node).Supported,
                WalkComplete(peer.Node),
                peer.Mark,
                _index.BehindCountFor(peer.Node),
                peer.DepartedAt));
        }

        var unverified = UnverifiedPeers();
        return new ConvergenceSummary(
            InitialSyncComplete,
            _index.Ready,
            unverified.Count > 0 ? _index.CountHeldOrBehind() : _index.BehindCount,
            _failing.Count,
            Interlocked.Read(ref _backupsSkipped),
            walks)
        {
            UnfinishedCopies = _unfinished.Count,
            StalledDatabases = StalledCatchUps,
            UnverifiedPeers = unverified,
            PendingPlatformStores = PendingPlatformStores(),
        };
    }

    private async ValueTask<ChangeIndexMark?> ProbeIndexMarkAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.Page(long.MaxValue, 1), cancellationToken);
        var page = answered switch
        {
            ChangeIndexPage found when string.Equals(found.Node, peer.Node, StringComparison.Ordinal) => found,
            ChangeIndexPage found => NoteWrongNode(peer, found.Node),
            PeerUnreachable unreachable => NoteUnreachable(peer, unreachable),
            PeerRejected rejected => NoteRejected(peer, rejected),
        };
        if (page is null)
        {
            Walk(peer.Node).Advertised = null;
            return null;
        }

        return new ChangeIndexMark(page.Incarnation, page.Generation, page.Ready);
    }

    private PeerWalk Walk(string node) => _walks.GetOrAdd(node, static _ => new PeerWalk());

    private bool WalkComplete(string node) =>
        Walk(node).Advertised is { Ready: true } advertised
        && _index.GetPeer(node) is { } known
        && string.Equals(known.Incarnation, advertised.Incarnation, StringComparison.Ordinal)
        && known.Mark >= advertised.Generation;

    private int PendingBehindCount()
    {
        var pending = 0;
        foreach (var databaseKey in _index.BehindKeys)
        {
            if (!_outdatedCopies.ContainsKey(databaseKey) && !IsForgiven(databaseKey))
            {
                pending++;
            }
        }

        return pending;
    }

    private bool IsForgiven(string databaseKey) =>
        _failing.TryGetValue(databaseKey, out var failing)
        && (HoldsCopy(databaseKey) || _timeProvider.GetElapsedTime(failing.FirstFailure) >= CatchUpBound);

    private List<PeerDescriptor> CollectSyncTargets(bool probeDeparted)
    {
        var peers = _discovery.GetPeers();
        var targets = new List<PeerDescriptor>(peers);
        var current = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < peers.Count; i++)
        {
            current.Add(peers[i].Node);
            _index.TrackPeer(peers[i]);
        }

        var now = _timeProvider.GetUtcNow();
        foreach (var known in _index.Peers())
        {
            if (current.Contains(known.Node) || IsBeingRead(known.Node))
            {
                continue;
            }

            if (known.DepartedAt is null && RetiredCleanly(known.Node))
            {
                ForgetDepartedPeer(known.Node);
                LogRetiredForgotten(_logger, known.Node);
            }
            else if (known.DepartedAt is not { } departedAt)
            {
                _index.DepartPeer(known.Node, now);
                LogPeerDeparting(_logger, known.Node);
                targets.Add(known.Descriptor);
            }
            else if (now - departedAt > DepartedPeerRetention)
            {
                LogDepartingAbandoned(_logger, known.Node, _index.BehindCountFor(known.Node));
                ForgetDepartedPeer(known.Node);
            }
            else if (probeDeparted || _discovery.IsReachable(known.Node))
            {
                targets.Add(known.Descriptor);
            }
        }

        return targets;
    }

    private async ValueTask<List<DatabaseReplicationSummary>?> WalkPeerAsync(PeerDescriptor peer, ChangeIndexMark? remote, CancellationToken cancellationToken)
    {
        var walk = Walk(peer.Node);
        walk.Supported = remote is not null;
        walk.Advertised = remote;
        if (remote is null || !_index.Ready || _index.GetPeer(peer.Node) is not { } known)
        {
            return null;
        }

        Dictionary<string, ChangeIndexRow>? pendingHot = null;
        var incarnation = known.Incarnation;
        var since = known.Mark;
        for (var pages = 0; pages < MaxPagesPerTick && !WalkComplete(peer.Node); pages++)
        {
            var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.Page(since, MaxIndexPage), cancellationToken);
            var page = answered switch
            {
                ChangeIndexPage found when string.Equals(found.Node, peer.Node, StringComparison.Ordinal) => found,
                ChangeIndexPage found => NoteWrongNode(peer, found.Node),
                PeerUnreachable unreachable => NoteUnreachable(peer, unreachable),
                PeerRejected rejected => NoteRejected(peer, rejected),
            };
            if (page is null)
            {
                walk.Advertised = null;
                return BuildWalkPullList(pendingHot);
            }

            if (!string.Equals(page.Incarnation, incarnation, StringComparison.Ordinal))
            {
                incarnation = page.Incarnation;
                if (since != 0)
                {
                    since = 0;
                    _index.SetPeerMark(peer.Node, incarnation, since);
                    continue;
                }
            }

            if (page.More && page.Rows.Count == 0)
            {
                _discovery.RecordLocalIssue(peer.Node, "Change index page has no continuation row.");
                return BuildWalkPullList(pendingHot);
            }

            for (var i = 0; i < page.Rows.Count; i++)
            {
                var row = page.Rows[i];
                if (IsTenantKey(row.DatabaseKey) && !await IsLocalRegionAllowedAsync(row.DatabaseKey, cancellationToken))
                {
                    _index.RemoveBehind(row.DatabaseKey, peer.Node);
                    pendingHot?.Remove(row.DatabaseKey);
                    continue;
                }

                if (ShouldPullWalkRow(peer.Node, row))
                {
                    (pendingHot ??= new Dictionary<string, ChangeIndexRow>(StringComparer.Ordinal))[row.DatabaseKey] = row;
                }
                else
                {
                    NoteRemoteRow(peer.Node, row);
                }
            }

            var previous = since;
            since = page.More ? page.Rows[^1].Generation : Math.Max(page.Rows.Count > 0 ? page.Rows[^1].Generation : since, page.Generation);
            _index.SetPeerMark(peer.Node, incarnation, since);
            if (!page.More && (page.Rows.Count > 0 || since <= previous || since >= remote.Generation))
            {
                break;
            }
        }

        if (WalkComplete(peer.Node))
        {
            NoteVerified(peer.Node);
        }

        return BuildWalkPullList(pendingHot);
    }

    private void TryForgetDrainedDepartedPeer(string node)
    {
        if (WalkComplete(node) && _index.GetPeer(node) is { DepartedAt: not null } && _index.BehindCountFor(node) == 0)
        {
            ForgetDepartedPeer(node);
            LogDepartedDrained(_logger, node);
        }
    }

    private static List<DatabaseReplicationSummary>? BuildWalkPullList(Dictionary<string, ChangeIndexRow>? pendingHot)
    {
        if (pendingHot is not { Count: > 0 })
        {
            return null;
        }

        var list = new List<DatabaseReplicationSummary>(pendingHot.Count);
        foreach (var row in pendingHot.Values)
        {
            list.Add(ToSummary(row));
        }

        return list;
    }

    private bool ShouldPullWalkRow(string node, ChangeIndexRow theirs)
    {
        if (!IsTenantKey(theirs.DatabaseKey) || !HoldsCopy(theirs.DatabaseKey))
        {
            return false;
        }

        var mine = _index.Get(theirs.DatabaseKey);
        if (mine is { Cold: true } || InSyncWith(mine, node, theirs))
        {
            return false;
        }

        RecordRemoteProgress(node, theirs);
        return true;
    }

    private void RecordRemoteProgress(string node, ChangeIndexRow theirs)
    {
        if (!IsTenantKey(theirs.DatabaseKey))
        {
            return;
        }

        _knownRemoteProgress.AddOrUpdate(
            (theirs.DatabaseKey, node),
            static (_, next) => next,
            static (_, current, next) => next.RestoreEpoch > current.RestoreEpoch
                ? next
                : next.RestoreEpoch == current.RestoreEpoch && (next.LastSeq > current.LastSeq || (next.LastSeq == current.LastSeq && next.Origins is not null))
                    ? next
                    : current,
            new RemoteProgress(theirs.LastSeq, theirs.RestoreEpoch, theirs.Origins));

        var mine = _index.Get(theirs.DatabaseKey);
        if (theirs.RestoreEpoch > (mine?.RestoreEpoch ?? 0))
        {
            NoteAuthoritativeRestoreEpoch(theirs.DatabaseKey, theirs.RestoreEpoch, node);
        }
    }

    private void NoteRemoteRow(string node, ChangeIndexRow theirs)
    {
        if (!IsTenantKey(theirs.DatabaseKey))
        {
            return;
        }

        RecordRemoteProgress(node, theirs);
        var mine = _index.Get(theirs.DatabaseKey);
        if (InSyncWith(mine, node, theirs) || LacksOnlyOwnOperations(mine, node, theirs))
        {
            _index.RemoveBehind(theirs.DatabaseKey, node);
        }
        else
        {
            var added = _index.AddBehind(theirs.DatabaseKey, node);
            if (HoldsCopy(theirs.DatabaseKey))
            {
                _latency.NotePending(theirs.DatabaseKey, node, added);
            }
        }
    }

    private void NotePlatformProgress(string databaseKey, string node, bool converged)
    {
        if (converged)
        {
            _latency.NoteCaughtUp(databaseKey, node);
        }
        else
        {
            _latency.NotePending(databaseKey, node, restart: false);
        }
    }

    private void ClearBehindIfCaughtUp(string databaseKey, string peerNode, long committedCursor)
    {
        if (_knownRemoteProgress.TryGetValue((databaseKey, peerNode), out var remote)
            && committedCursor >= remote.LastSeq
            && _index.Get(databaseKey) is { } mine
            && mine.RestoreEpoch >= remote.RestoreEpoch)
        {
            _index.RemoveBehind(databaseKey, peerNode);
        }
    }

    private void ForgetRemoteProgress(string databaseKey)
    {
        foreach (var key in _knownRemoteProgress.Keys)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                _knownRemoteProgress.TryRemove(key, out _);
            }
        }
    }

    private static bool InSyncWith(ChangeIndexRow? mine, string node, ChangeIndexRow theirs) =>
        (theirs.LastSeq <= 0 && theirs.RestoreEpoch <= (mine?.RestoreEpoch ?? 0))
        || (mine is not null && mine.RestoreEpoch == theirs.RestoreEpoch && mine.CursorFor(node) >= theirs.LastSeq);

    private static ChangeIndexRow ToRow(DatabaseReplicationSummary summary)
    {
        var cursors = new Dictionary<string, long>(summary.PeerCursors.Count, StringComparer.Ordinal);
        for (var i = 0; i < summary.PeerCursors.Count; i++)
        {
            cursors[summary.PeerCursors[i].PeerNode] = summary.PeerCursors[i].LastSeq;
        }

        return new ChangeIndexRow(summary.DatabaseKey, 0, summary.LastSeq, summary.MaxHlc, summary.RestoreEpoch, Cold: false) { Cursors = cursors, Origins = summary.Origins };
    }

    private static DatabaseReplicationSummary ToSummary(ChangeIndexRow row) =>
        new(row.DatabaseKey, row.LastSeq, row.MaxHlc, []) { RestoreEpoch = row.RestoreEpoch, Origins = row.Origins };

    private static bool IsTenantKey(string databaseKey) =>
        IsReplicableDatabaseKey(databaseKey) && !PlatformReplication.IsStore(databaseKey);

    private void StartIndexRecovery()
    {
        if (Interlocked.Exchange(ref _recoveryStarted, 1) == 0)
        {
            _ = RecoverIndexGuardedAsync();
        }
    }

    private async Task RecoverIndexGuardedAsync()
    {
        try
        {
            await RecoverIndexAsync(_shutdown.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Volatile.Write(ref _recoveryStarted, 0);
            LogRecoveryFailed(_logger, ex);
        }
    }

    private async Task RecoverIndexAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (_index.NeedsRecovery)
        {
            var startedAt = _index.DurableGeneration;
            _index.ResetPeerMarks();
            var held = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (databaseKey, _) in _engine.EnumerateDatabaseFiles())
            {
                if (IsTenantKey(databaseKey) && !_unfinished.Contains(databaseKey))
                {
                    held.Add(databaseKey);
                }
            }

            var unreadable = 0;
            var opened = 0;
            var started = _timeProvider.GetTimestamp();
            await Parallel.ForEachAsync(
                held,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, RecoveryReaders, 8), CancellationToken = cancellationToken },
                async (databaseKey, token) =>
                {
                    var readAt = _index.Changes;
                    var position = await _engine.ReadHeldPositionAsync(databaseKey, token);
                    var failed = position.Summary switch
                    {
                        DatabaseReplicationSummary found => NoteHeld(found, readAt),
                        StorageFailure failure => NoteUnreadable(databaseKey, failure),
                    };
                    Interlocked.Add(ref unreadable, failed);
                    Interlocked.Add(ref opened, position.Opened ? 1 : 0);
                    _uses?.NoteHeld(databaseKey);
                });
            DocumentEngine.ReturnFreeMemory();

            var hot = held.Count;
            var removed = await ListColdAsync(held, cancellationToken)
                ? _index.RemoveUnheld(held, startedAt, _engine.DatabaseExists)
                : 0;
            await _index.FlushAsync(cancellationToken);
            var elapsedMs = (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
            LogIndexRecovered(_logger, hot, held.Count - hot, removed, unreadable, opened, elapsedMs);
        }

        _index.MarkReady();
        NoteActivity();
    }

    private int NoteHeld(DatabaseReplicationSummary summary, long readAt)
    {
        _index.NoteState(summary.DatabaseKey, summary.LastSeq, summary.MaxHlc, summary.RestoreEpoch, summary.PeerCursors, summary.Origins, cold: false, readAt);
        return 0;
    }

    private int NoteUnreadable(string databaseKey, StorageFailure failure)
    {
        LogRecoveryReadFailed(_logger, databaseKey, failure.Detail);
        return 1;
    }

    private async ValueTask<bool> ListColdAsync(HashSet<string> held, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _coldLister) is not { } lister)
        {
            return true;
        }

        string? after = null;
        while (true)
        {
            var readAt = _index.Changes;
            var listed = await lister(after, cancellationToken);
            var page = listed switch
            {
                IReadOnlyList<ColdDatabaseState> states => states,
                StorageFailure failure => NoteColdListFailed(failure),
            };
            if (page is null)
            {
                return false;
            }

            for (var i = 0; i < page.Count; i++)
            {
                if (IsTenantKey(page[i].DatabaseKey) && held.Add(page[i].DatabaseKey))
                {
                    _index.NoteState(page[i].DatabaseKey, page[i].LastSeq, page[i].MaxHlc, page[i].RestoreEpoch, null, null, cold: true, readAt);
                }
            }

            if (page.Count < ColdListPage)
            {
                return true;
            }

            after = page[^1].DatabaseKey;
        }
    }

    private IReadOnlyList<ColdDatabaseState>? NoteColdListFailed(StorageFailure failure)
    {
        LogRecoveryReadFailed(_logger, "cold tier states", failure.Detail);
        return null;
    }

    private ChangeIndexPage? NoteWrongNode(PeerDescriptor peer, string answeredBy)
    {
        _discovery.RecordLocalIssue(peer.Node, $"Change index answered by {answeredBy}.");
        return null;
    }

    private ChangeIndexPage? NoteUnreachable(PeerDescriptor peer, PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return null;
    }

    private ChangeIndexPage? NoteRejected(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return null;
    }

    private sealed class PeerWalk
    {
        private int _supported = 1;
        private ChangeIndexMark? _advertised;

        public bool Supported
        {
            get => Volatile.Read(ref _supported) == 1;
            set => Volatile.Write(ref _supported, value ? 1 : 0);
        }

        public ChangeIndexMark? Advertised
        {
            get => Volatile.Read(ref _advertised);
            set => Volatile.Write(ref _advertised, value);
        }
    }

    [LoggerMessage(EventId = 7112, Level = LogLevel.Information, Message = "Replication peer {Node} left the peer list; draining its outstanding operations before forgetting it")]
    private static partial void LogPeerDeparting(ILogger logger, string node);

    [LoggerMessage(EventId = 7113, Level = LogLevel.Information, Message = "Replication drained departed peer {Node}")]
    private static partial void LogDepartedDrained(ILogger logger, string node);

    [LoggerMessage(EventId = 7114, Level = LogLevel.Error, Message = "Replication abandoned departed peer {Node} after it stayed undrained past the retention window ({Behind} database(s) still behind it)")]
    private static partial void LogDepartingAbandoned(ILogger logger, string node, int behind);

    [LoggerMessage(EventId = 7155, Level = LogLevel.Information, Message = "Replication forgot peer {Node} as soon as it left the peer list: it retired after handing off everything this node needed from it")]
    private static partial void LogRetiredForgotten(ILogger logger, string node);

    [LoggerMessage(EventId = 7116, Level = LogLevel.Information, Message = "Replication change index rebuilt from local state: {Hot} hot and {Cold} cold database(s), {Removed} stale row(s) removed, {Unreadable} unreadable, {Opened} opened completely, {ElapsedMs} ms")]
    private static partial void LogIndexRecovered(ILogger logger, int hot, int cold, int removed, int unreadable, int opened, long elapsedMs);

    [LoggerMessage(EventId = 7117, Level = LogLevel.Warning, Message = "Replication change index recovery could not read {Subject}: {Detail}")]
    private static partial void LogRecoveryReadFailed(ILogger logger, string subject, string detail);

    [LoggerMessage(EventId = 7119, Level = LogLevel.Error, Message = "Replication change index recovery failed; it restarts on the next anti-entropy tick")]
    private static partial void LogRecoveryFailed(ILogger logger, Exception exception);
}
