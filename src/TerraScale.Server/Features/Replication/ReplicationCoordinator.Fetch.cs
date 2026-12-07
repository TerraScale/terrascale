using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public readonly record struct DatabaseRecorded(string DatabaseKey);

public readonly record struct DatabaseUnrecorded(string DatabaseKey);

public readonly union DatabaseRecordOutcome(DatabaseRecorded, DatabaseUnrecorded, StorageFailure);

public readonly record struct PeerHolds(PeerDescriptor Peer, ChangeIndexRow Row);

public readonly record struct PeerHoldsNothing(string Node);

public readonly record struct PeerCannotTell(string Node);

public readonly union PeerHoldAnswer(PeerHolds, PeerHoldsNothing, PeerCannotTell);

public sealed partial class ReplicationCoordinator
{
    private Func<string, CancellationToken, ValueTask<DatabaseRecordOutcome>>? _recordChecker;

    public void SetDatabaseRecordChecker(Func<string, CancellationToken, ValueTask<DatabaseRecordOutcome>>? checker) =>
        Volatile.Write(ref _recordChecker, checker);

    private async ValueTask<DatabaseRecordOutcome> CheckRecordedAsync(string databaseKey, CancellationToken cancellationToken) =>
        Volatile.Read(ref _recordChecker) is { } checker
            ? await checker(databaseKey, cancellationToken)
            : new DatabaseRecorded(databaseKey);

    private async ValueTask<ReadGateOutcome> FetchMissingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var cold = await CheckLocalColdAsync(databaseKey, cancellationToken);
        return cold switch
        {
            LocalColdDatabase found => await ServeLocalColdAsync(found, cancellationToken),
            LocalNotCold => await FetchFromPeersAsync(databaseKey, cancellationToken),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private async ValueTask<ReadGateOutcome> ServeLocalColdAsync(LocalColdDatabase found, CancellationToken cancellationToken)
    {
        _index.NoteState(found.DatabaseKey, found.LastSeq, found.MaxHlc, found.RestoreEpoch, null, cold: true);
        return await CatchUpHeldAsync(found.DatabaseKey, cancellationToken);
    }

    private async ValueTask<ReadGateOutcome> FetchFromPeersAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var peers = _discovery.GetPeers();
        var answers = new PeerHoldAnswer[peers.Count];
        await Parallel.ForAsync(
            0,
            peers.Count,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
            async (i, token) => answers[i] = await AskHoldsAsync(peers[i], databaseKey, token));

        var holders = 0;
        var fetched = 0;
        var unanswered = new List<string>();
        for (var i = 0; i < answers.Length; i++)
        {
            var step = answers[i] switch
            {
                PeerHolds holds => await FetchFromHolderAsync(holds, databaseKey, cancellationToken),
                PeerHoldsNothing nothing => HoldsNothing(databaseKey, nothing.Node),
                PeerCannotTell unknown => new FetchStep(Holder: false, Fetched: false, Unanswered: unknown.Node),
            };
            holders += step.Holder ? 1 : 0;
            fetched += step.Fetched ? 1 : 0;
            if (step.Unanswered is { } node)
            {
                unanswered.Add(node);
            }
        }

        if (holders == 0)
        {
            return unanswered.Count == 0
                ? await AdoptFetchedAsync(databaseKey, unanswered, cancellationToken)
                : new GateUnavailable(databaseKey);
        }

        if (fetched == 0)
        {
            for (var i = 0; i < unanswered.Count; i++)
            {
                _index.AddBehind(databaseKey, unanswered[i]);
            }

            RecordCatchUp(databaseKey, caughtUp: false);
            return _failing.TryGetValue(databaseKey, out var failing)
                ? AfterFailure(databaseKey, failing, _timeProvider.GetTimestamp())
                : new GateCatchingUp(databaseKey);
        }

        return await AdoptFetchedAsync(databaseKey, unanswered, cancellationToken);
    }

    private async ValueTask<PeerHoldAnswer> AskHoldsAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        if (!_discovery.IsReachable(peer.Node))
        {
            return new PeerCannotTell(peer.Node);
        }

        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(databaseKey), cancellationToken);
        return answered switch
        {
            ChangeIndexPage page when !string.Equals(page.Node, peer.Node, StringComparison.Ordinal) => WrongNode(peer, page.Node),
            ChangeIndexPage { Rows.Count: > 0 } page => new PeerHolds(peer, page.Rows[0]),
            ChangeIndexPage { Certain: true } => new PeerHoldsNothing(peer.Node),
            ChangeIndexPage => new PeerCannotTell(peer.Node),
            PeerUnreachable unreachable => Unreachable(peer, unreachable),
            PeerRejected => new PeerCannotTell(peer.Node),
        };
    }

    private PeerCannotTell WrongNode(PeerDescriptor peer, string answeredBy)
    {
        _discovery.RecordLocalIssue(peer.Node, $"Change index answered by {answeredBy}.");
        return new PeerCannotTell(peer.Node);
    }

    private PeerCannotTell Unreachable(PeerDescriptor peer, PeerUnreachable unreachable)
    {
        _discovery.Record(peer.Node, unreachable.Reason);
        return new PeerCannotTell(peer.Node);
    }

    private async ValueTask<FetchStep> FetchFromHolderAsync(PeerHolds holds, string databaseKey, CancellationToken cancellationToken)
    {
        if (!await CatchUpRowAsync(holds.Peer, databaseKey, holds.Row, cancellationToken))
        {
            return new FetchStep(Holder: true, Fetched: false, Unanswered: holds.Peer.Node);
        }

        _index.RemoveBehind(databaseKey, holds.Peer.Node);
        return new FetchStep(Holder: true, Fetched: true, Unanswered: null);
    }

    private FetchStep HoldsNothing(string databaseKey, string node)
    {
        _index.RemoveBehind(databaseKey, node);
        return new FetchStep(Holder: false, Fetched: false, Unanswered: null);
    }

    private async ValueTask<ReadGateOutcome> AdoptFetchedAsync(string databaseKey, List<string> unanswered, CancellationToken cancellationToken)
    {
        if (!_engine.DatabaseExists(databaseKey))
        {
            var created = await _engine.CreateEmptyDatabaseAsync(databaseKey, cancellationToken);
            var failed = created switch
            {
                DbCreatedEmpty => false,
                DbAlreadyLocal => false,
                StorageFailure => true,
            };
            if (failed)
            {
                return new GateUnavailable(databaseKey);
            }
        }

        var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => Adopted(found, unanswered),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private ReadGateOutcome Adopted(DatabaseReplicationSummary found, List<string> unanswered)
    {
        NoteHeld(found);
        for (var i = 0; i < unanswered.Count; i++)
        {
            _index.AddBehind(found.DatabaseKey, unanswered[i]);
        }

        RecordCatchUp(found.DatabaseKey, caughtUp: true);
        return _index.Peek(found.DatabaseKey).Behind.Length == 0 ? new GateOpen(found.DatabaseKey) : new GateStale(found.DatabaseKey);
    }

    private readonly record struct FetchStep(bool Holder, bool Fetched, string? Unanswered);
}
