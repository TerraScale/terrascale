using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct RowInSync(string DatabaseKey);

public readonly record struct RowDeferred(string DatabaseKey);

public readonly record struct RowFailed(string DatabaseKey, string Reason);

public readonly union RowSyncOutcome(RowInSync, RowDeferred, RowFailed);

public readonly record struct ColdDatabaseState(string DatabaseKey, long LastSeq, long MaxHlc, long RestoreEpoch);

public readonly union ColdListOutcome(IReadOnlyList<ColdDatabaseState>, StorageFailure);

public sealed record PeerWalkView(string Node, string Region, bool Reachable, bool Supported, bool Complete, long Mark, int Behind, DateTimeOffset? DepartedAt);

public sealed record ConvergenceSummary(bool InitialSyncComplete, bool IndexReady, bool GateArmed, int BehindDatabases, IReadOnlyList<PeerWalkView> Walks);

public sealed partial class ReplicationCoordinator
{
    public const int MaxIndexPage = 256;

    public const int ColdListPage = 1000;

    public static readonly TimeSpan DepartedPeerRetention = TimeSpan.FromDays(7);

    private const int MaxPagesPerTick = 64;

    private readonly ConcurrentDictionary<string, PeerWalk> _walks = new(StringComparer.Ordinal);
    private readonly Lock _settleLock = new();
    private readonly HashSet<string> _systemSettled = new(StringComparer.Ordinal);
    private Func<string?, CancellationToken, ValueTask<ColdListOutcome>>? _coldLister;
    private bool _systemPulled;
    private int _systemFresh = -1;
    private int _initialSyncComplete;
    private int _recoveryStarted;

    public bool InitialSyncComplete
    {
        get
        {
            if (Volatile.Read(ref _initialSyncComplete) == 1)
            {
                return true;
            }

            var peers = _discovery.GetPeers();
            if (peers.Count > 0)
            {
                lock (_settleLock)
                {
                    for (var i = 0; i < peers.Count; i++)
                    {
                        if (!_systemSettled.Contains(peers[i].Node))
                        {
                            return false;
                        }
                    }

                    if (_systemFresh != 0 && !_systemPulled)
                    {
                        return false;
                    }
                }
            }

            Volatile.Write(ref _initialSyncComplete, 1);
            return true;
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
            var walk = Walk(peer.Node);
            walks.Add(new PeerWalkView(
                peer.Node,
                peer.Region,
                _discovery.IsReachable(peer.Node),
                walk.Supported,
                walk.Complete,
                peer.Mark,
                _index.BehindCountFor(peer.Node),
                peer.DepartedAt));
        }

        return new ConvergenceSummary(InitialSyncComplete, _index.Ready, GateArmed, _index.BehindCount, walks);
    }

    private PeerWalk Walk(string node) => _walks.GetOrAdd(node, static _ => new PeerWalk());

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
                Walk(known.Node).Complete = false;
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
        if (remote is null || !_index.Ready || _index.GetPeer(peer.Node) is not { } known)
        {
            return;
        }

        var incarnation = known.Incarnation;
        var since = known.Mark;
        if (string.Equals(incarnation, remote.Incarnation, StringComparison.Ordinal) && since >= remote.Generation)
        {
            CompleteWalk(peer.Node, walk, remote.Ready);
            return;
        }

        for (var pages = 0; pages < MaxPagesPerTick; pages++)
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
                var outcome = await ReconcileRowAsync(peer, page.Rows[i], cancellationToken);
                if (outcome is RowFailed failed)
                {
                    _index.AddBehind(failed.DatabaseKey, peer.Node);
                    ArmGate();
                    LogRowFailed(_logger, failed.DatabaseKey, peer.Node, failed.Reason);
                }
            }

            if (page.Rows.Count > 0)
            {
                since = page.Rows[^1].Generation;
            }

            _index.SetPeerMark(peer.Node, incarnation, since);
            if (!page.More)
            {
                CompleteWalk(peer.Node, walk, remote.Ready);
                return;
            }
        }
    }

    private void CompleteWalk(string node, PeerWalk walk, bool remoteReady)
    {
        if (!remoteReady)
        {
            return;
        }

        if (_index.GetPeer(node) is { DepartedAt: not null } && _index.BehindCountFor(node) == 0)
        {
            _index.ForgetPeer(node);
            _walks.TryRemove(node, out _);
            LogDepartedDrained(_logger, node);
            return;
        }

        if (walk.Complete)
        {
            return;
        }

        walk.Complete = true;
        foreach (var verified in _verified.Keys)
        {
            if (string.Equals(verified.Node, node, StringComparison.Ordinal))
            {
                _verified.TryRemove(verified, out _);
            }
        }
    }

    private async ValueTask<RowSyncOutcome> ReconcileRowAsync(PeerDescriptor peer, ChangeIndexRow row, CancellationToken cancellationToken)
    {
        var databaseKey = row.DatabaseKey;
        if (!IsTenantKey(databaseKey) || InSyncWith(_index.Get(databaseKey), peer.Node, row))
        {
            return new RowInSync(databaseKey);
        }

        if (_engine.DatabaseExists(databaseKey) || (!row.Cold && _index.Get(databaseKey) is null))
        {
            return await SyncDatabaseFromPeerAsync(peer, ToSummary(row), cancellationToken)
                ? new RowInSync(databaseKey)
                : new RowFailed(databaseKey, $"Catching up {databaseKey} from {peer.Node} did not complete.");
        }

        _index.AddBehind(databaseKey, peer.Node);
        ArmGate();
        return new RowDeferred(databaseKey);
    }

    private static bool InSyncWith(ChangeIndexRow? mine, string node, ChangeIndexRow theirs) =>
        (theirs.LastSeq <= 0 && theirs.RestoreEpoch <= (mine?.RestoreEpoch ?? 0))
        || (mine is not null && mine.RestoreEpoch == theirs.RestoreEpoch && mine.CursorFor(node) >= theirs.LastSeq);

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
            var held = new HashSet<string>(StringComparer.Ordinal);
            var unreadable = 0;
            foreach (var (databaseKey, _) in _engine.EnumerateDatabaseFiles())
            {
                if (!IsTenantKey(databaseKey) || !held.Add(databaseKey))
                {
                    continue;
                }

                var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
                switch (summary)
                {
                    case DatabaseReplicationSummary found:
                        _index.NoteSummary(found, cold: false);
                        break;
                    case StorageFailure failure:
                        unreadable++;
                        LogRecoveryReadFailed(_logger, databaseKey, failure.Detail);
                        break;
                }
            }

            var hot = held.Count;
            var listedCold = await ListColdAsync(held, cancellationToken);
            var removed = 0;
            if (listedCold)
            {
                foreach (var databaseKey in _index.Keys())
                {
                    if (!held.Contains(databaseKey))
                    {
                        _index.Remove(databaseKey);
                        removed++;
                    }
                }
            }

            await _index.FlushAsync(cancellationToken);
            LogIndexRecovered(_logger, hot, held.Count - hot, removed, unreadable);
        }

        _index.MarkReady();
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
                    _index.NoteColdState(page[i].DatabaseKey, page[i].LastSeq, page[i].MaxHlc, page[i].RestoreEpoch);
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
        _discovery.Record(peer.Node, unreachable.Reason);
        return null;
    }

    private ChangeIndexPage? NoteRejected(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return null;
    }

    private sealed class PeerWalk
    {
        private int _complete;
        private int _supported = 1;

        public bool Complete
        {
            get => Volatile.Read(ref _complete) == 1;
            set => Volatile.Write(ref _complete, value ? 1 : 0);
        }

        public bool Supported
        {
            get => Volatile.Read(ref _supported) == 1;
            set => Volatile.Write(ref _supported, value ? 1 : 0);
        }
    }

    [LoggerMessage(EventId = 7112, Level = LogLevel.Information, Message = "Replication peer {Node} left the peer list; draining its outstanding operations before forgetting it")]
    private static partial void LogPeerDeparting(ILogger logger, string node);

    [LoggerMessage(EventId = 7113, Level = LogLevel.Information, Message = "Replication drained departed peer {Node}")]
    private static partial void LogDepartedDrained(ILogger logger, string node);

    [LoggerMessage(EventId = 7114, Level = LogLevel.Error, Message = "Replication abandoned departed peer {Node} after it stayed undrained past the retention window ({Behind} database(s) still behind it)")]
    private static partial void LogDepartingAbandoned(ILogger logger, string node, int behind);

    [LoggerMessage(EventId = 7115, Level = LogLevel.Warning, Message = "Replication could not catch up {DatabaseKey} from {Node}; it stays pending and the walk continues: {Reason}")]
    private static partial void LogRowFailed(ILogger logger, string databaseKey, string node, string reason);

    [LoggerMessage(EventId = 7116, Level = LogLevel.Information, Message = "Replication change index rebuilt from local state: {Hot} hot and {Cold} cold database(s), {Removed} stale row(s) removed, {Unreadable} unreadable")]
    private static partial void LogIndexRecovered(ILogger logger, int hot, int cold, int removed, int unreadable);

    [LoggerMessage(EventId = 7119, Level = LogLevel.Error, Message = "Replication change index recovery failed; it restarts on the next anti-entropy tick")]
    private static partial void LogRecoveryFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7117, Level = LogLevel.Warning, Message = "Replication change index recovery could not read {Subject}: {Detail}")]
    private static partial void LogRecoveryReadFailed(ILogger logger, string subject, string detail);
}
