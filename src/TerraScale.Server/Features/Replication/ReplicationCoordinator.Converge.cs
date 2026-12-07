using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct FirstAccessReady(string DatabaseKey);

public readonly record struct FirstAccessPending(string DatabaseKey);

public readonly union FirstAccessOutcome(FirstAccessReady, FirstAccessPending);

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan DepartedPeerRetention = TimeSpan.FromDays(7);

    private const long ReconcileClockMarginMs = 60_000;

    private readonly Lock _walkGate = new();
    private readonly Dictionary<string, PeerWalkRuntime> _walkRuntime = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<bool>> _firstAccess = new(StringComparer.Ordinal);
    private readonly HashSet<string> _systemSettled = new(StringComparer.Ordinal);
    private int _initialSyncComplete;

    public bool InitialSyncComplete
    {
        get
        {
            if (Volatile.Read(ref _initialSyncComplete) == 1)
            {
                return true;
            }

            var peers = _discovery.GetPeers();
            lock (_walkGate)
            {
                for (var i = 0; i < peers.Count; i++)
                {
                    if (!_systemSettled.Contains(peers[i].Node))
                    {
                        return false;
                    }
                }
            }

            Volatile.Write(ref _initialSyncComplete, 1);
            return true;
        }
    }

    public async Task ConvergenceLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_config.AntiEntropyInterval, _timeProvider);
        do
        {
            await RunConvergenceRoundAsync(cancellationToken);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    public bool NeedsFirstAccessSync(string databaseKey) => PeersBehindFor(databaseKey).Count > 0;

    public async ValueTask<FirstAccessOutcome> EnsureFirstAccessAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var behind = PeersBehindFor(databaseKey);
        if (behind.Count == 0)
        {
            return new FirstAccessReady(databaseKey);
        }

        Task<bool>? running;
        lock (_walkGate)
        {
            if (!_firstAccess.TryGetValue(databaseKey, out running))
            {
                running = RunFirstAccessAsync(databaseKey, behind);
                _firstAccess[databaseKey] = running;
            }
        }

        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(running, Task.Delay(_config.BookmarkWaitTimeout, _timeProvider, waitCancellation.Token));
        await waitCancellation.CancelAsync();
        return running.IsCompletedSuccessfully && running.Result && PeersBehindFor(databaseKey).Count == 0
            ? new FirstAccessReady(databaseKey)
            : new FirstAccessPending(databaseKey);
    }

    public IReadOnlyList<DepartingPeerState> GetDepartingPeers()
    {
        var entries = _ledger.Snapshot();
        var departing = new List<DepartingPeerState>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].DepartedAt is { } departedAt)
            {
                departing.Add(new DepartingPeerState(entries[i].Node, entries[i].Region, departedAt, _discovery.IsReachable(entries[i].Node)));
            }
        }

        return departing;
    }

    private void SettleSystem(string node)
    {
        lock (_walkGate)
        {
            _systemSettled.Add(node);
        }
    }

    private void MarkPeerFailed(string node)
    {
        var runtime = Runtime(node);
        lock (_walkGate)
        {
            runtime.FailedSinceCompletion = true;
        }
    }

    private PeerWalkRuntime Runtime(string node)
    {
        lock (_walkGate)
        {
            if (!_walkRuntime.TryGetValue(node, out var runtime))
            {
                runtime = new PeerWalkRuntime();
                _walkRuntime[node] = runtime;
            }

            return runtime;
        }
    }

    private List<PeerDescriptor> PeersBehindFor(string databaseKey)
    {
        if (!IsReplicableDatabaseKey(databaseKey) || string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return [];
        }

        var peers = _discovery.GetPeers();
        var behind = new List<PeerDescriptor>();
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (_discovery.IsReachable(peer.Node) && IsBehindPeer(peer.Node, databaseKey))
            {
                behind.Add(peer);
            }
        }

        return behind;
    }

    private bool IsBehindPeer(string node, string databaseKey)
    {
        var entry = _ledger.Get(node);
        var pending = entry is not null && entry.Pending.Contains(databaseKey, StringComparer.Ordinal);
        lock (_walkGate)
        {
            if (!_walkRuntime.TryGetValue(node, out var runtime))
            {
                return true;
            }

            if (runtime.Blocked || runtime.Verified.Contains(databaseKey))
            {
                return false;
            }

            if (runtime.CompletedSinceBoot)
            {
                return pending;
            }

            return pending
                || !runtime.WalkStartedThisBoot
                || entry?.Walk is not { After: { } after }
                || string.CompareOrdinal(databaseKey, after) > 0;
        }
    }

    private async Task<bool> RunFirstAccessAsync(string databaseKey, List<PeerDescriptor> peers)
    {
        await Task.Yield();
        try
        {
            var settled = new bool[peers.Count];
            await Parallel.ForAsync(
                0,
                peers.Count,
                new ParallelOptions { CancellationToken = _shutdown.Token, MaxDegreeOfParallelism = MaxPeerParallelism },
                async (i, token) => settled[i] = await FirstAccessFromPeerAsync(peers[i], databaseKey, token));
            return Array.TrueForAll(settled, static done => done);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            lock (_walkGate)
            {
                _firstAccess.Remove(databaseKey);
            }
        }
    }

    private async ValueTask<bool> FirstAccessFromPeerAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var answered = await _client.GetInventoryAsync(peer, InventoryQuery.ForKey(databaseKey), cancellationToken);
        var remote = answered switch
        {
            ReplicationInventoryResponse response when string.Equals(response.Node, peer.Node, StringComparison.Ordinal) =>
                new InventoryAnswer(true, FindSummary(response.Databases, databaseKey)),
            ReplicationInventoryResponse response => BlockPeer(peer, $"Inventory answered by {response.Node}."),
            PeerUnreachable unreachable => NoteUnreachableAnswer(peer, unreachable),
            PeerRejected rejected => BlockPeer(peer, rejected),
        };
        if (!remote.Answered)
        {
            return true;
        }

        var synced = remote.Summary is not { } summary || await SyncDatabaseFromPeerAsync(peer, summary, cancellationToken);
        if (synced)
        {
            var runtime = Runtime(peer.Node);
            lock (_walkGate)
            {
                runtime.Verified.Add(databaseKey);
            }
        }

        return synced || !_discovery.IsReachable(peer.Node);
    }

    private async ValueTask RunConvergenceRoundAsync(CancellationToken cancellationToken)
    {
        var peers = _discovery.GetPeers();
        var current = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < peers.Count; i++)
        {
            current.Add(peers[i].Node);
            _ledger.Track(peers[i]);
        }

        var now = _timeProvider.GetUtcNow();
        var entries = _ledger.Snapshot();
        var targets = new List<string>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (current.Contains(entry.Node))
            {
                targets.Add(entry.Node);
                continue;
            }

            if (entry.DepartedAt is null)
            {
                _ledger.Update(entry with { DepartedAt = now, Walk = null });
                LogPeerDeparting(_logger, entry.Node);
                targets.Add(entry.Node);
            }
            else if (now - entry.DepartedAt.Value > DepartedPeerRetention)
            {
                _ledger.Remove(entry.Node);
                LogDepartingAbandoned(_logger, entry.Node, entry.Pending.Count);
            }
            else
            {
                targets.Add(entry.Node);
            }
        }

        if (targets.Count == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
            async (node, token) => await ReconcilePeerAsync(node, token));
    }

    private async ValueTask ReconcilePeerAsync(string node, CancellationToken cancellationToken)
    {
        if (_ledger.Get(node) is not { } entry)
        {
            return;
        }

        var peer = entry.Descriptor;
        var runtime = Runtime(node);
        entry = await RetryPendingAsync(peer, entry, cancellationToken);
        var walk = entry.Walk;
        if (walk is null)
        {
            bool due;
            lock (_walkGate)
            {
                due = entry.ReconciledThroughMs < 0
                    || entry.DepartedAt is not null
                    || !runtime.CompletedSinceBoot
                    || runtime.FailedSinceCompletion
                    || _timeProvider.GetElapsedTime(runtime.LastCompletedTimestamp) >= _config.ReconcileInterval;
                if (due)
                {
                    runtime.WalkStartedThisBoot = true;
                }
            }

            if (!due)
            {
                return;
            }

            var since = entry.ReconciledThroughMs < 0 ? 0 : Math.Max(0, entry.ReconciledThroughMs - ReconcileClockMarginMs);
            walk = new PeerWalkState(since, -1, null);
            entry = entry with { Walk = walk };
            _ledger.Update(entry);
        }

        var page = await _client.GetInventoryAsync(peer, InventoryQuery.Page(walk.ModifiedSinceMs, walk.After, MaxInventoryPage), cancellationToken);
        var response = page switch
        {
            ReplicationInventoryResponse found when string.Equals(found.Node, node, StringComparison.Ordinal) => found,
            ReplicationInventoryResponse found => NoteWalkFailure(peer, runtime, $"Inventory answered by {found.Node}."),
            PeerUnreachable unreachable => NoteWalkFailure(peer, runtime, unreachable),
            PeerRejected rejected => NoteWalkFailure(peer, runtime, rejected),
        };
        if (response is null)
        {
            return;
        }

        lock (_walkGate)
        {
            runtime.Blocked = false;
        }

        var startedAt = walk.StartedAtMs < 0 ? response.ScannedAtMs : walk.StartedAtMs;
        var pending = new List<string>(entry.Pending);
        for (var i = 0; i < response.Databases.Count; i++)
        {
            var databaseKey = response.Databases[i].DatabaseKey;
            var synced = await SyncDatabaseFromPeerAsync(peer, response.Databases[i], cancellationToken);
            pending.Remove(databaseKey);
            if (!synced)
            {
                pending.Add(databaseKey);
            }
        }

        if (response.NextAfter is { } next)
        {
            _ledger.Update(entry with { Walk = walk with { StartedAtMs = startedAt, After = next }, Pending = pending });
            return;
        }

        CompleteWalk(entry with { Walk = null, ReconciledThroughMs = startedAt, Pending = pending }, runtime);
    }

    private void CompleteWalk(PeerLedgerEntry entry, PeerWalkRuntime runtime)
    {
        lock (_walkGate)
        {
            runtime.CompletedSinceBoot = runtime.WalkStartedThisBoot;
            runtime.FailedSinceCompletion = false;
            runtime.LastCompletedTimestamp = _timeProvider.GetTimestamp();
            runtime.Verified.Clear();
        }

        if (entry.DepartedAt is not null && entry.Pending.Count == 0 && runtime.CompletedSinceBoot)
        {
            _ledger.Remove(entry.Node);
            LogDepartedDrained(_logger, entry.Node);
            return;
        }

        _ledger.Update(entry);
        LogWalkCompleted(_logger, entry.Node, entry.Pending.Count);
    }

    private async ValueTask<PeerLedgerEntry> RetryPendingAsync(PeerDescriptor peer, PeerLedgerEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Pending.Count == 0 || !_discovery.IsReachable(peer.Node))
        {
            return entry;
        }

        var remaining = new List<string>(entry.Pending);
        var budget = Math.Min(remaining.Count, MaxInventoryPage);
        for (var i = 0; i < budget; i++)
        {
            var databaseKey = entry.Pending[i];
            var answered = await _client.GetInventoryAsync(peer, InventoryQuery.ForKey(databaseKey), cancellationToken);
            if (answered is not ReplicationInventoryResponse response || !string.Equals(response.Node, peer.Node, StringComparison.Ordinal))
            {
                break;
            }

            if (FindSummary(response.Databases, databaseKey) is not { } summary || await SyncDatabaseFromPeerAsync(peer, summary, cancellationToken))
            {
                remaining.Remove(databaseKey);
            }
        }

        if (remaining.Count == entry.Pending.Count)
        {
            return entry;
        }

        var updated = entry with { Pending = remaining };
        _ledger.Update(updated);
        return updated;
    }

    private ReplicationInventoryResponse? NoteWalkFailure(PeerDescriptor peer, PeerWalkRuntime runtime, PeerUnreachable unreachable)
    {
        _discovery.Record(peer.Node, unreachable.Reason);
        lock (_walkGate)
        {
            runtime.FailedSinceCompletion = true;
        }

        return null;
    }

    private ReplicationInventoryResponse? NoteWalkFailure(PeerDescriptor peer, PeerWalkRuntime runtime, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        lock (_walkGate)
        {
            runtime.FailedSinceCompletion = true;
            runtime.Blocked = true;
        }

        return null;
    }

    private ReplicationInventoryResponse? NoteWalkFailure(PeerDescriptor peer, PeerWalkRuntime runtime, string reason)
    {
        _discovery.RecordLocalIssue(peer.Node, reason);
        lock (_walkGate)
        {
            runtime.FailedSinceCompletion = true;
            runtime.Blocked = true;
        }

        return null;
    }

    private InventoryAnswer NoteUnreachableAnswer(PeerDescriptor peer, PeerUnreachable unreachable)
    {
        _discovery.Record(peer.Node, unreachable.Reason);
        return new InventoryAnswer(false, null);
    }

    private InventoryAnswer BlockPeer(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        var runtime = Runtime(peer.Node);
        lock (_walkGate)
        {
            runtime.Blocked = true;
        }

        return new InventoryAnswer(false, null);
    }

    private InventoryAnswer BlockPeer(PeerDescriptor peer, string reason)
    {
        _discovery.RecordLocalIssue(peer.Node, reason);
        var runtime = Runtime(peer.Node);
        lock (_walkGate)
        {
            runtime.Blocked = true;
        }

        return new InventoryAnswer(false, null);
    }

    private readonly record struct InventoryAnswer(bool Answered, DatabaseReplicationSummary? Summary);

    private sealed class PeerWalkRuntime
    {
        public bool CompletedSinceBoot { get; set; }

        public bool WalkStartedThisBoot { get; set; }

        public bool FailedSinceCompletion { get; set; }

        public bool Blocked { get; set; }

        public long LastCompletedTimestamp { get; set; }

        public HashSet<string> Verified { get; } = new(StringComparer.Ordinal);
    }

    [LoggerMessage(EventId = 7112, Level = LogLevel.Information, Message = "Replication peer {Node} left the peer list; draining its outstanding operations before forgetting it")]
    private static partial void LogPeerDeparting(ILogger logger, string node);

    [LoggerMessage(EventId = 7113, Level = LogLevel.Information, Message = "Replication drained departed peer {Node}")]
    private static partial void LogDepartedDrained(ILogger logger, string node);

    [LoggerMessage(EventId = 7114, Level = LogLevel.Error, Message = "Replication abandoned departed peer {Node} after it stayed undrained past the retention window ({Pending} database(s) still pending)")]
    private static partial void LogDepartingAbandoned(ILogger logger, string node, int pending);

    [LoggerMessage(EventId = 7115, Level = LogLevel.Information, Message = "Replication reconciled every database with peer {Node} ({Pending} database(s) pending retry)")]
    private static partial void LogWalkCompleted(ILogger logger, string node, int pending);
}
