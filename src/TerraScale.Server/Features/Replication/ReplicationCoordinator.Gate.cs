using System.Collections.Concurrent;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public readonly record struct GateOpen(string DatabaseKey);

public readonly record struct GateCatchingUp(string DatabaseKey);

public readonly record struct GateStale(string DatabaseKey);

public readonly record struct GateUnavailable(string DatabaseKey);

public readonly union ReadGateOutcome(GateOpen, GateCatchingUp, GateStale, GateUnavailable);

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan CatchUpBound = TimeSpan.FromSeconds(60);

    private const int MaxConcurrentCatchUps = 8;
    private const int BehindRetryPerTick = 32;

    private readonly SemaphoreSlim _catchUpSlots = new(MaxConcurrentCatchUps, MaxConcurrentCatchUps);
    private readonly ConcurrentDictionary<string, Task<bool>> _catchUps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<VerifiedKey, byte> _verified = new();
    private readonly ConcurrentDictionary<string, long> _failingSince = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reportedBehind = new(StringComparer.Ordinal);
    private string? _behindRetryAfter;
    private int _gateArmed = 1;

    public bool GateArmed => Volatile.Read(ref _gateArmed) == 1;

    public async ValueTask<ReadGateOutcome> PassReadGateAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!IsTenantKey(databaseKey))
        {
            return new GateOpen(databaseKey);
        }

        if (PeersToVerify(databaseKey).Count > 0)
        {
            var catchUp = SharedCatchUp(databaseKey);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var finished = await Task.WhenAny(catchUp, Task.Delay(_config.BookmarkWaitTimeout, _timeProvider, wait.Token));
            await wait.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(finished, catchUp) || !await catchUp)
            {
                return Unfinished(databaseKey);
            }
        }

        if (_failingSince.TryRemove(databaseKey, out _))
        {
            _reportedBehind.TryRemove(databaseKey, out _);
        }

        return _index.BehindPeers(databaseKey).Length > 0 ? new GateStale(databaseKey) : new GateOpen(databaseKey);
    }

    public bool IsCaughtUp(string databaseKey) =>
        !GateArmed || !IsTenantKey(databaseKey) || (PeersToVerify(databaseKey).Count == 0 && _index.BehindPeers(databaseKey).Length == 0);

    private void ArmGate() => Volatile.Write(ref _gateArmed, 1);

    private void RecomputeGate()
    {
        var armed = _index.BehindCount > 0 || !_index.Ready;
        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count && !armed; i++)
        {
            var walk = Walk(peers[i].Node);
            armed = walk.Supported && !walk.Complete && _discovery.IsReachable(peers[i].Node);
        }

        Volatile.Write(ref _gateArmed, armed ? 1 : 0);
        if (!armed)
        {
            _verified.Clear();
        }
    }

    private ReadGateOutcome Unfinished(string databaseKey)
    {
        var now = _timeProvider.GetTimestamp();
        var since = _failingSince.GetOrAdd(databaseKey, now);
        if (_timeProvider.GetElapsedTime(since, now) < CatchUpBound)
        {
            return new GateCatchingUp(databaseKey);
        }

        var local = _engine.DatabaseExists(databaseKey) || _index.Get(databaseKey) is { Cold: true };
        if (_reportedBehind.TryAdd(databaseKey, 0))
        {
            LogCatchUpExpired(_logger, databaseKey, CatchUpBound.TotalSeconds, local);
        }

        return local ? new GateStale(databaseKey) : new GateUnavailable(databaseKey);
    }

    private List<PeerDescriptor> PeersToVerify(string databaseKey)
    {
        var targets = new List<PeerDescriptor>();
        var behind = _index.BehindPeers(databaseKey);
        for (var i = 0; i < behind.Length; i++)
        {
            if (_discovery.IsReachable(behind[i])
                && (_discovery.Find(behind[i]) ?? _index.GetPeer(behind[i])?.Descriptor) is { } holder)
            {
                targets.Add(holder);
            }
        }

        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            var walk = Walk(peers[i].Node);
            if (walk.Supported
                && !walk.Complete
                && _discovery.IsReachable(peers[i].Node)
                && Array.IndexOf(behind, peers[i].Node) < 0
                && !_verified.ContainsKey(new VerifiedKey(peers[i].Node, databaseKey)))
            {
                targets.Add(peers[i]);
            }
        }

        return targets;
    }

    private Task<bool> SharedCatchUp(string databaseKey)
    {
        while (true)
        {
            if (_catchUps.TryGetValue(databaseKey, out var running))
            {
                return running;
            }

            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_catchUps.TryAdd(databaseKey, done.Task))
            {
                _ = RunSharedCatchUpAsync(databaseKey, done);
                return done.Task;
            }
        }
    }

    private async Task RunSharedCatchUpAsync(string databaseKey, TaskCompletionSource<bool> done)
    {
        var token = _shutdown.Token;
        try
        {
            await _catchUpSlots.WaitAsync(token);
            try
            {
                var targets = PeersToVerify(databaseKey);
                var caughtUp = true;
                for (var i = 0; i < targets.Count; i++)
                {
                    caughtUp &= await CatchUpFromPeerAsync(targets[i], databaseKey, token);
                }

                _catchUps.TryRemove(new KeyValuePair<string, Task<bool>>(databaseKey, done.Task));
                done.TrySetResult(caughtUp);
            }
            finally
            {
                _catchUpSlots.Release();
            }
        }
        catch (Exception ex)
        {
            _catchUps.TryRemove(new KeyValuePair<string, Task<bool>>(databaseKey, done.Task));
            done.TrySetException(ex);
        }
    }

    private async ValueTask<bool> CatchUpFromPeerAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(databaseKey), cancellationToken);
        var caughtUp = answered switch
        {
            ChangeIndexPage { Rows.Count: 0 } => true,
            ChangeIndexPage page => await CatchUpRowAsync(peer, page.Rows[0], cancellationToken),
            PeerUnreachable unreachable => SkipUnreachable(peer, unreachable) is null,
            PeerRejected { StatusCode: StatusCodes.Status404NotFound } => true,
            PeerRejected { StatusCode: StatusCodes.Status503ServiceUnavailable } => (await PullDatabaseAsync(peer, databaseKey, highWaterHint: -1, cancellationToken)).CaughtUp,
            PeerRejected rejected => ConfirmationRejected(peer, rejected) is null,
        };
        if (caughtUp && answered is not PeerUnreachable)
        {
            _index.RemoveBehind(databaseKey, peer.Node);
            _verified.TryAdd(new VerifiedKey(peer.Node, databaseKey), 0);
        }

        return caughtUp;
    }

    private async ValueTask<bool> CatchUpRowAsync(PeerDescriptor peer, ChangeIndexRow row, CancellationToken cancellationToken)
    {
        if (InSyncWith(_index.Get(row.DatabaseKey), peer.Node, row))
        {
            return true;
        }

        if (!_engine.DatabaseExists(row.DatabaseKey)
            && _index.Get(row.DatabaseKey) is { Cold: true }
            && !await HydrateForCatchUpAsync(peer, row.DatabaseKey, cancellationToken))
        {
            return false;
        }

        return await SyncDatabaseFromPeerAsync(peer, ToSummary(row), cancellationToken);
    }

    private async ValueTask RetryBehindAsync(CancellationToken cancellationToken)
    {
        if (_index.BehindCount == 0)
        {
            return;
        }

        var keys = _index.BehindKeysAfter(Volatile.Read(ref _behindRetryAfter), BehindRetryPerTick);
        Volatile.Write(ref _behindRetryAfter, keys.Count == BehindRetryPerTick ? keys[^1] : null);
        var pending = new List<Task<bool>>(keys.Count);
        for (var i = 0; i < keys.Count; i++)
        {
            if (_engine.DatabaseExists(keys[i]) || HeldByDepartedPeer(keys[i]))
            {
                pending.Add(SharedCatchUp(keys[i]));
            }
        }

        if (pending.Count > 0)
        {
            await Task.WhenAll(pending).WaitAsync(cancellationToken);
        }
    }

    private bool HeldByDepartedPeer(string databaseKey)
    {
        var behind = _index.BehindPeers(databaseKey);
        for (var i = 0; i < behind.Length; i++)
        {
            if (_index.GetPeer(behind[i]) is { DepartedAt: not null })
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct VerifiedKey(string Node, string DatabaseKey);

    [LoggerMessage(EventId = 7118, Level = LogLevel.Error, Message = "Replication could not catch up {DatabaseKey} from its reachable peers within {Seconds}s (local copy held: {HasLocalCopy}); a held copy is served marked behind, a missing one is refused rather than created empty")]
    private static partial void LogCatchUpExpired(ILogger logger, string databaseKey, double seconds, bool hasLocalCopy);
}
