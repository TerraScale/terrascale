using System.Collections.Concurrent;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan IdleRoundCeiling = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PendingPeerRoundCeiling = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, byte> _owedPeers = new(StringComparer.Ordinal);
    private TaskCompletionSource _roundWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _activity;
    private int _quietRounds;

    public void RequestRound() => Volatile.Read(ref _roundWake).TrySetResult();

    private void NoteActivity()
    {
        Interlocked.Increment(ref _activity);
        RequestRound();
    }

    private void OwePeer(string node)
    {
        if (node.Length > 0)
        {
            _owedPeers.TryAdd(node, 0);
        }
    }

    private void OweAllPeers()
    {
        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            OwePeer(peers[i].Node);
        }
    }

    private bool TakeOwed(string node) => _owedPeers.TryRemove(node, out _);

    private CadenceMark Mark() => new(Interlocked.Read(ref _activity), _discovery.ReachabilityChanges, _discovery.GetPeers());

    private void SettleRound(CadenceMark before)
    {
        var after = Mark();
        var quiet = before.Activity == after.Activity
            && before.ReachabilityChanges == after.ReachabilityChanges
            && ReferenceEquals(before.Peers, after.Peers);
        Volatile.Write(ref _quietRounds, quiet ? Math.Min(Volatile.Read(ref _quietRounds) + 1, 30) : 0);
    }

    private TimeSpan RoundDelay(int quietRounds)
    {
        var interval = _config.AntiEntropyInterval;
        var idle = PeerAwaitsContact() ? PendingPeerRoundCeiling : IdleRoundCeiling;
        var ceiling = interval > idle ? interval : idle;
        var delay = interval;
        for (var i = 0; i < quietRounds && delay < ceiling; i++)
        {
            delay += delay;
        }

        return delay < ceiling ? delay : ceiling;
    }

    private bool PeerAwaitsContact()
    {
        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (_owedPeers.ContainsKey(peers[i].Node) || !_discovery.IsReachable(peers[i].Node))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask WaitForNextRoundAsync(long roundStarted, Task wake, CancellationToken cancellationToken)
    {
        var spacing = _config.AntiEntropyInterval - _timeProvider.GetElapsedTime(roundStarted);
        if (spacing > TimeSpan.Zero)
        {
            await Task.Delay(spacing, _timeProvider, cancellationToken);
        }

        var remaining = RoundDelay(Volatile.Read(ref _quietRounds)) - _timeProvider.GetElapsedTime(roundStarted);
        if (remaining <= TimeSpan.Zero || wake.IsCompleted)
        {
            return;
        }

        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(wake, Task.Delay(remaining, _timeProvider, delayCancellation.Token));
        await delayCancellation.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private Task ArmRoundWake()
    {
        var current = Volatile.Read(ref _roundWake);
        if (current.Task.IsCompleted)
        {
            Interlocked.CompareExchange(ref _roundWake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), current);
        }

        return Volatile.Read(ref _roundWake).Task;
    }

    private readonly record struct CadenceMark(long Activity, long ReachabilityChanges, IReadOnlyList<PeerDescriptor> Peers);
}
