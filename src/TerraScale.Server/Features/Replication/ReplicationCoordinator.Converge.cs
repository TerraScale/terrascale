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

    public IReadOnlyList<string> UnverifiedPeers { get; init; } = [];
}

public sealed partial class ReplicationCoordinator
{
    public const int MaxIndexPage = 256;

    public const int ColdListPage = 1000;

    public static readonly TimeSpan DepartedPeerRetention = TimeSpan.FromDays(7);

    private const int MaxPagesPerTick = 64;

    private readonly ConcurrentDictionary<string, PeerWalk> _walks = new(StringComparer.Ordinal);
    private readonly Lock _settleLock = new();
    private readonly HashSet<string> _systemSettled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _verifiedPeers = new(StringComparer.Ordinal);
    private readonly bool _uncleanStart;
    private int _allVerified;
    private Func<string?, CancellationToken, ValueTask<ColdListOutcome>>? _coldLister;
    private bool _systemPulled;
    private int _systemFresh = -1;
    private int _initialSyncComplete;
    private int _catalogCurrent;
    private int _recoveryStarted;
    private long _systemSeq = -1;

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
            bool fresh;
            lock (_settleLock)
            {
                for (var i = 0; i < peers.Count; i++)
                {
                    if (!_systemSettled.Contains(peers[i].Node))
                    {
                        return false;
                    }
                }

                fresh = _systemFresh != 0;
                if (peers.Count > 0 && fresh && !_systemPulled)
                {
                    return false;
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
                    if (!_systemSettled.Contains(peers[i].Node))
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
            UnverifiedPeers = unverified,
        };
    }

    private bool Unverified()
    {
        if (!_uncleanStart || Volatile.Read(ref _allVerified) == 1)
        {
            return false;
        }

        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (!_verifiedPeers.ContainsKey(peers[i].Node))
            {
                return true;
            }
        }

        Volatile.Write(ref _allVerified, 1);
        return false;
    }

    private List<string> UnverifiedPeers()
    {
        var pending = new List<string>();
        if (!_uncleanStart || Volatile.Read(ref _allVerified) == 1)
        {
            return pending;
        }

        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (!_verifiedPeers.ContainsKey(peers[i].Node))
            {
                pending.Add(peers[i].Node);
            }
        }

        if (pending.Count == 0)
        {
            Volatile.Write(ref _allVerified, 1);
        }

        return pending;
    }

    private void NoteVerified(string node)
    {
        if (_uncleanStart && _index.Ready && _verifiedPeers.TryAdd(node, 0))
        {
            LogPeerVerified(_logger, node);
        }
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
            if (!_failing.ContainsKey(databaseKey))
            {
                pending++;
            }
        }

        return pending;
    }

    private void SettleSystem(string node, bool pulled)
    {
        lock (_settleLock)
        {
            _systemSettled.Add(node);
            _systemPulled |= pulled;
        }
    }

    private async ValueTask DetectFreshSystemAsync(CancellationToken cancellationToken)
    {
        var summary = await _engine.GetReplicationSummaryAsync(SystemStore.SystemDb, cancellationToken);
        var fresh = summary switch
        {
            DatabaseReplicationSummary found => !found.PeerCursors.Any(static cursor => cursor.LastSeq > 0),
            StorageFailure => true,
        };
        if (summary is DatabaseReplicationSummary known)
        {
            NoteSystemSeq(known.LastSeq);
        }

        lock (_settleLock)
        {
            _systemFresh = fresh ? 1 : 0;
        }
    }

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
            if (current.Contains(known.Node))
            {
                continue;
            }

            if (known.DepartedAt is not { } departedAt)
            {
                _index.DepartPeer(known.Node, now);
                LogPeerDeparting(_logger, known.Node);
                targets.Add(known.Descriptor);
            }
            else if (now - departedAt > DepartedPeerRetention)
            {
                LogDepartingAbandoned(_logger, known.Node, _index.BehindCountFor(known.Node));
                _index.ForgetPeer(known.Node);
                _walks.TryRemove(known.Node, out _);
            }
            else if (probeDeparted || _discovery.IsReachable(known.Node))
            {
                targets.Add(known.Descriptor);
            }
        }

        return targets;
    }

    private async ValueTask WalkPeerAsync(PeerDescriptor peer, ChangeIndexMark? remote, CancellationToken cancellationToken)
    {
        var walk = Walk(peer.Node);
        walk.Supported = remote is not null;
        walk.Advertised = remote;
        if (remote is null || !_index.Ready || _index.GetPeer(peer.Node) is not { } known)
        {
            return;
        }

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
                return;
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

            for (var i = 0; i < page.Rows.Count; i++)
            {
                NoteRemoteRow(peer.Node, page.Rows[i]);
            }

            since = page.More ? page.Rows[^1].Generation : Math.Max(page.Rows.Count > 0 ? page.Rows[^1].Generation : since, page.Generation);
            _index.SetPeerMark(peer.Node, incarnation, since);
            if (!page.More)
            {
                break;
            }
        }

        if (WalkComplete(peer.Node))
        {
            NoteVerified(peer.Node);
        }

        if (WalkComplete(peer.Node) && _index.GetPeer(peer.Node) is { DepartedAt: not null } && _index.BehindCountFor(peer.Node) == 0)
        {
            _index.ForgetPeer(peer.Node);
            _walks.TryRemove(peer.Node, out _);
            LogDepartedDrained(_logger, peer.Node);
        }
    }

    private void NoteRemoteRow(string node, ChangeIndexRow theirs)
    {
        if (!IsTenantKey(theirs.DatabaseKey))
        {
            return;
        }

        if (InSyncWith(_index.Get(theirs.DatabaseKey), node, theirs))
        {
            _index.RemoveBehind(theirs.DatabaseKey, node);
        }
        else
        {
            _index.AddBehind(theirs.DatabaseKey, node);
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

        return new ChangeIndexRow(summary.DatabaseKey, 0, summary.LastSeq, summary.MaxHlc, summary.RestoreEpoch, Cold: false) { Cursors = cursors };
    }

    private static DatabaseReplicationSummary ToSummary(ChangeIndexRow row) =>
        new(row.DatabaseKey, row.LastSeq, row.MaxHlc, []) { RestoreEpoch = row.RestoreEpoch };

    private static bool IsTenantKey(string databaseKey) =>
        IsReplicableDatabaseKey(databaseKey) && !string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal);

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
            await Parallel.ForEachAsync(
                held,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8), CancellationToken = cancellationToken },
                async (databaseKey, token) =>
                {
                    var summary = await _engine.GetReplicationSummaryAsync(databaseKey, token);
                    var failed = summary switch
                    {
                        DatabaseReplicationSummary found => NoteHeld(found),
                        StorageFailure failure => NoteUnreadable(databaseKey, failure),
                    };
                    Interlocked.Add(ref unreadable, failed);
                });

            var hot = held.Count;
            var removed = await ListColdAsync(held, cancellationToken)
                ? _index.RemoveUnheld(held, startedAt, _engine.DatabaseExists)
                : 0;
            await _index.FlushAsync(cancellationToken);
            LogIndexRecovered(_logger, hot, held.Count - hot, removed, unreadable);
        }

        _index.MarkReady();
    }

    private int NoteHeld(DatabaseReplicationSummary summary)
    {
        _index.NoteState(summary.DatabaseKey, summary.LastSeq, summary.MaxHlc, summary.RestoreEpoch, summary.PeerCursors, cold: false);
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
                    _index.NoteState(page[i].DatabaseKey, page[i].LastSeq, page[i].MaxHlc, page[i].RestoreEpoch, null, cold: true);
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

    [LoggerMessage(EventId = 7116, Level = LogLevel.Information, Message = "Replication change index rebuilt from local state: {Hot} hot and {Cold} cold database(s), {Removed} stale row(s) removed, {Unreadable} unreadable")]
    private static partial void LogIndexRecovered(ILogger logger, int hot, int cold, int removed, int unreadable);

    [LoggerMessage(EventId = 7117, Level = LogLevel.Warning, Message = "Replication change index recovery could not read {Subject}: {Detail}")]
    private static partial void LogRecoveryReadFailed(ILogger logger, string subject, string detail);

    [LoggerMessage(EventId = 7108, Level = LogLevel.Information, Message = "Replication verified every local copy against peer {Node} after an unclean shutdown")]
    private static partial void LogPeerVerified(ILogger logger, string node);

    [LoggerMessage(EventId = 7119, Level = LogLevel.Error, Message = "Replication change index recovery failed; it restarts on the next anti-entropy tick")]
    private static partial void LogRecoveryFailed(ILogger logger, Exception exception);
}
