using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PendingTieWinner(long Epoch, string RestoredByNode, long RestoredHlc);

public sealed partial class ReplicationCoordinator
{
    private readonly Lock _tieGate = new();
    private readonly Dictionary<string, PendingTieWinner> _pendingTieWinners = new(StringComparer.Ordinal);
    private int _pendingTieCount;

    public void BeginTieAdoption(string databaseKey, PendingTieWinner winner)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        lock (_tieGate)
        {
            if (!_pendingTieWinners.TryGetValue(databaseKey, out var existing) || Outranks(winner, existing))
            {
                _pendingTieWinners[databaseKey] = winner;
                Volatile.Write(ref _pendingTieCount, _pendingTieWinners.Count);
            }
        }
    }

    internal bool HasAnyPendingTie(string databaseKey)
    {
        if (Volatile.Read(ref _pendingTieCount) == 0)
        {
            return false;
        }

        lock (_tieGate)
        {
            return _pendingTieWinners.ContainsKey(databaseKey);
        }
    }

    public PendingTieWinner? PendingTieFor(string databaseKey)
    {
        lock (_tieGate)
        {
            return _pendingTieWinners.TryGetValue(databaseKey, out var pending) ? pending : null;
        }
    }

    private bool HasPendingTie(string databaseKey, long localApplied)
    {
        lock (_tieGate)
        {
            if (!_pendingTieWinners.TryGetValue(databaseKey, out var pending))
            {
                return false;
            }

            if (pending.Epoch < localApplied)
            {
                _pendingTieWinners.Remove(databaseKey);
                Volatile.Write(ref _pendingTieCount, _pendingTieWinners.Count);
                return false;
            }

            return true;
        }
    }

    private void SettleTieAdoption(string databaseKey, string sourceNode, long restoreEpoch)
    {
        lock (_tieGate)
        {
            if (_pendingTieWinners.TryGetValue(databaseKey, out var pending)
                && (restoreEpoch > pending.Epoch
                    || (restoreEpoch == pending.Epoch && string.Equals(sourceNode, pending.RestoredByNode, StringComparison.Ordinal))))
            {
                _pendingTieWinners.Remove(databaseKey);
                Volatile.Write(ref _pendingTieCount, _pendingTieWinners.Count);
            }
        }
    }

    private void ForgetPendingTie(string databaseKey)
    {
        lock (_tieGate)
        {
            if (_pendingTieWinners.Remove(databaseKey))
            {
                Volatile.Write(ref _pendingTieCount, _pendingTieWinners.Count);
            }
        }
    }

    private async ValueTask<bool> RetryPendingTieAsync(PeerDescriptor via, string databaseKey, bool locallyCold, CancellationToken cancellationToken)
    {
        if (PendingTieFor(databaseKey) is not { } pending)
        {
            return true;
        }

        var winner = via;
        if (!string.Equals(via.Node, pending.RestoredByNode, StringComparison.Ordinal))
        {
            if (_discovery.Find(pending.RestoredByNode) is not { } found)
            {
                _active.RequestCatchUp(databaseKey);
                return false;
            }

            winner = found;
        }

        return await AdoptPeerRestoreAsync(winner, databaseKey, pending.Epoch, locallyCold, cancellationToken, force: true);
    }

    private bool ShouldSkipRestoreAdoption(
        RestoreEpochViewOutcome recheck,
        string databaseKey,
        string sourceNode,
        long restoreEpoch,
        bool force) => recheck switch
    {
        RestoreEpochView view => ShouldSkipForView(view, databaseKey, sourceNode, restoreEpoch, force),
        StorageFailure => false,
    };

    private bool ShouldSkipForView(
        RestoreEpochView view,
        string databaseKey,
        string sourceNode,
        long restoreEpoch,
        bool force)
    {
        var highestKnown = Math.Max(view.LocalApplied, view.Authoritative);
        if (highestKnown > restoreEpoch)
        {
            SettleTieAdoption(databaseKey, sourceNode, highestKnown);
            return true;
        }

        if (!force)
        {
            return view.LocalApplied >= restoreEpoch && !view.LocallyCold;
        }

        return PendingTieFor(databaseKey) is not { } pending
            || pending.Epoch != restoreEpoch
            || !string.Equals(pending.RestoredByNode, sourceNode, StringComparison.Ordinal);
    }

    private static bool Outranks(PendingTieWinner candidate, PendingTieWinner existing)
    {
        var byEpoch = candidate.Epoch.CompareTo(existing.Epoch);
        if (byEpoch != 0)
        {
            return byEpoch > 0;
        }

        var byHlc = candidate.RestoredHlc.CompareTo(existing.RestoredHlc);
        return byHlc != 0 ? byHlc > 0 : string.CompareOrdinal(candidate.RestoredByNode, existing.RestoredByNode) > 0;
    }
}
