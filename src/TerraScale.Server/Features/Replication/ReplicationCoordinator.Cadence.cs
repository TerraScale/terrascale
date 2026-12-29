using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan IdleRoundCeiling = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PendingPeerRoundCeiling = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, byte> _owedPeers = new(StringComparer.Ordinal);
    private IReadOnlyList<PeerDescriptor> _lastRoundPeers = [];
    private TaskCompletionSource _roundWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _activity;
    private int _quietRounds;

    public void RequestRound() => Volatile.Read(ref _roundWake).TrySetResult();

    public void NoteSyncHint() => NoteActivity();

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

    private void OwePeerAndWake(string node)
    {
        if (node.Length > 0 && _owedPeers.TryAdd(node, 0) && _discovery.IsReachable(node))
        {
            NoteActivity();
        }
    }

    private void RestoreOwed(string node)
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

    private void OweAllPeersAndWake(IReadOnlyList<PeerDescriptor> peers)
    {
        var wake = false;
        for (var i = 0; i < peers.Count; i++)
        {
            if (_owedPeers.TryAdd(peers[i].Node, 0) && _discovery.IsReachable(peers[i].Node))
            {
                wake = true;
            }
        }

        if (wake)
        {
            NoteActivity();
        }
    }

    private void OweAddedPeers(IReadOnlyList<PeerDescriptor> current)
    {
        var previous = Volatile.Read(ref _lastRoundPeers);
        if (ReferenceEquals(current, previous))
        {
            return;
        }

        var changed = false;
        for (var i = 0; i < current.Count; i++)
        {
            var peer = current[i];
            var found = false;
            for (var j = 0; j < previous.Count; j++)
            {
                if (string.Equals(previous[j].Node, peer.Node, StringComparison.Ordinal)
                    && string.Equals(previous[j].Url, peer.Url, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                OwePeer(peer.Node);
                changed = true;
            }
        }

        Volatile.Write(ref _lastRoundPeers, current);
        if (changed)
        {
            NoteActivity();
        }
    }

    private bool TakeOwed(string node) => _owedPeers.TryRemove(node, out _);

    private void NotePushGapIfAny(IReadOnlyList<OpLogEntry> entries, string sourcePeerNode, ApplyRemoteBatchOutcome outcome)
    {
        var appliedBatch = outcome switch
        {
            ApplyRemoteBatchResult result => result,
            ApplyRemoteBatchPartial partial => partial.Applied,
            StorageFailure => null,
        };
        if (appliedBatch is null)
        {
            return;
        }

        var maxSeq = 0L;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { } entry && entry.Seq > maxSeq)
            {
                maxSeq = entry.Seq;
            }
        }

        if (appliedBatch.DeferredCount > 0
            || (appliedBatch.CommittedPeerCursor > 0 && maxSeq > 0 && appliedBatch.CommittedPeerCursor < maxSeq)
            || (appliedBatch.AppliedCount > 0 && appliedBatch.CommittedPeerCursor == 0))
        {
            OwePeerAndWake(sourcePeerNode);
        }
    }

    private ReplicationStatusResponse? RecordFailure(PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return null;
    }

    private void RecordUnreachable(PeerUnreachable unreachable)
    {
        OwePeer(unreachable.PeerNode);
        _discovery.RecordFailure(unreachable.PeerNode, unreachable.Reason, unreachable.StartedAt);
    }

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
            OwePeer(peer.Node);
            _discovery.RecordFailure(peer.Node, Describe(rejected), rejected.StartedAt);
        }
        else
        {
            if (rejected.StatusCode is StatusCodes.Status408RequestTimeout or StatusCodes.Status429TooManyRequests or StatusCodes.Status403Forbidden)
            {
                OwePeer(peer.Node);
            }

            _discovery.RecordLocalIssue(peer.Node, Describe(rejected));
        }
    }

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
