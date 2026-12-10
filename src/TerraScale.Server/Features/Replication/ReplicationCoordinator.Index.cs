using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed record ChangeIndexQuery(string? Key, long Since, int Limit)
{
    public static ChangeIndexQuery ForKey(string databaseKey) => new(databaseKey, 0, 1);

    public static ChangeIndexQuery Page(long since, int limit) => new(null, since, limit);

    public string ToRelativePath() => Key is { } key
        ? $"internal/replication/index?key={Uri.EscapeDataString(key)}"
        : string.Create(CultureInfo.InvariantCulture, $"internal/replication/index?since={Since}&limit={Limit}");
}

public readonly record struct ChangeIndexKeyUnknown(string Detail);

public readonly union ChangeIndexKeyOutcome(ChangeIndexPage, ChangeIndexKeyUnknown);

public readonly record struct PeersConfirmed(long ThroughSeq);

public readonly record struct PeersUnconfirmed(string Reason);

public readonly union PeerConfirmationOutcome(PeersConfirmed, PeersUnconfirmed);

public sealed partial class ReplicationCoordinator
{
    public async ValueTask<ChangeIndexPageOutcome> ReadChangeIndexPageAsync(
        long since,
        int limit,
        CancellationToken cancellationToken,
        string? peerRegion = null)
    {
        var outcome = await _index.ReadPageAsync(_config.NodeId, since, Math.Clamp(limit, 1, MaxIndexPage), cancellationToken);
        if (peerRegion is null || outcome is not ChangeIndexPage page || page.Rows.Count == 0)
        {
            return outcome;
        }

        var filtered = new List<ChangeIndexRow>(page.Rows.Count);
        for (var i = 0; i < page.Rows.Count; i++)
        {
            if (await IsRegionAllowedForPeerAsync(page.Rows[i].DatabaseKey, peerRegion, cancellationToken))
            {
                filtered.Add(page.Rows[i]);
            }
        }

        return filtered.Count == page.Rows.Count ? page : page with { Rows = filtered };
    }

    public async ValueTask<ChangeIndexKeyOutcome> AnswerHoldsAsync(
        string databaseKey,
        CancellationToken cancellationToken,
        string? peerRegion = null)
    {
        if (peerRegion is not null && IsTenantKey(databaseKey) && !await IsRegionAllowedForPeerAsync(databaseKey, peerRegion, cancellationToken))
        {
            return KeyAnswer(null);
        }

        if (_unfinished.Contains(databaseKey))
        {
            return KeyAnswer(null);
        }

        if (_index.Ready && _index.Get(databaseKey) is { } indexed)
        {
            return HasPendingTie(databaseKey, indexed.RestoreEpoch) ? PendingTie(databaseKey) : KeyAnswer(indexed);
        }

        if (_engine.DatabaseExists(databaseKey))
        {
            var local = await _engine.GetHeldReplicationSummaryAsync(databaseKey, cancellationToken);
            return local switch
            {
                DatabaseReplicationSummary found when HasPendingTie(databaseKey, found.RestoreEpoch) => PendingTie(databaseKey),
                DatabaseReplicationSummary found => KeyAnswer(ToRow(found)),
                StorageFailure failure => new ChangeIndexKeyUnknown(failure.Detail),
            };
        }

        if (Volatile.Read(ref _coldChecker) is not { } checker)
        {
            return new ChangeIndexKeyUnknown("Object storage is not wired on this node yet.");
        }

        var cold = await checker(databaseKey, cancellationToken);
        return cold switch
        {
            LocalColdDatabase found when HasPendingTie(databaseKey, found.RestoreEpoch) => PendingTie(databaseKey),
            LocalColdDatabase found => KeyAnswer(new ChangeIndexRow(found.DatabaseKey, 0, found.LastSeq, found.MaxHlc, found.RestoreEpoch, Cold: true)),
            LocalNotCold => KeyAnswer(null),
            StorageFailure failure => new ChangeIndexKeyUnknown(failure.Detail),
        };
    }

    private static ChangeIndexKeyUnknown PendingTie(string databaseKey) =>
        new($"Database '{databaseKey}' has a pending restore tie adoption.");

    private ChangeIndexPage KeyAnswer(ChangeIndexRow? row) =>
        new(_config.NodeId, _index.Incarnation, _index.DurableGeneration, row is null ? [] : [row], false) { Certain = true };

    public void NoteHeldSummary(DatabaseReplicationSummary summary)
    {
        if (IsTenantKey(summary.DatabaseKey) && !_unfinished.Contains(summary.DatabaseKey) && _engine.DatabaseExists(summary.DatabaseKey))
        {
            NoteHeld(summary);
        }
    }

    public void NoteEvicted(string databaseKey)
    {
        ForgetDatabase(databaseKey);
        _index.NoteResidency(databaseKey, cold: true);
    }

    public async ValueTask<PeerConfirmationOutcome> ConfirmPeersHoldAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_unfinished.Contains(databaseKey))
        {
            return new PeersUnconfirmed($"The local copy of {databaseKey} is an unfinished fetch.");
        }

        var local = await _engine.GetHeldReplicationSummaryAsync(databaseKey, cancellationToken);
        var summary = local switch
        {
            DatabaseReplicationSummary found => found,
            StorageFailure => null,
        };
        if (summary is null)
        {
            return new PeersUnconfirmed($"The local replication summary of {databaseKey} is unreadable.");
        }

        NoteHeldSummary(summary);
        if (summary.LastSeq <= 0)
        {
            return new PeersConfirmed(summary.LastSeq);
        }

        var peers = await FilterPeersForDatabaseAsync(databaseKey, _discovery.GetPeers(), cancellationToken);
        var answers = new string?[peers.Count];
        await Parallel.ForAsync(
            0,
            peers.Count,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
            async (i, token) => answers[i] = _discovery.IsReachable(peers[i].Node)
                ? await ConfirmPeerAsync(peers[i], summary, token)
                : null);
        for (var i = 0; i < answers.Length; i++)
        {
            if (answers[i] is { } reason)
            {
                return new PeersUnconfirmed(reason);
            }
        }

        return new PeersConfirmed(summary.LastSeq);
    }

    private async ValueTask<string?> ConfirmPeerAsync(PeerDescriptor peer, DatabaseReplicationSummary local, CancellationToken cancellationToken)
    {
        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(local.DatabaseKey), cancellationToken);
        return answered switch
        {
            ChangeIndexPage page when string.Equals(page.Node, peer.Node, StringComparison.Ordinal) =>
                CompareConfirmation(peer.Node, local, page.Rows.Count > 0 ? page.Rows[0] : null),
            ChangeIndexPage page => $"Peer {peer.Node} answered as {page.Node}.",
            PeerUnreachable unreachable => SkipUnreachable(peer, unreachable),
            PeerRejected rejected => ConfirmationRejected(peer, rejected),
        };
    }

    private string? SkipUnreachable(PeerDescriptor peer, PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return null;
    }

    private string ConfirmationRejected(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return $"Peer {peer.Node} could not confirm: {Describe(rejected)}";
    }

    private string? CompareConfirmation(string peerNode, DatabaseReplicationSummary local, ChangeIndexRow? remote)
    {
        if (remote is null)
        {
            return $"Peer {peerNode} does not hold {local.DatabaseKey} yet.";
        }

        if (remote.Cold)
        {
            return null;
        }

        if (remote.RestoreEpoch != local.RestoreEpoch)
        {
            return $"Peer {peerNode} is at restore epoch {remote.RestoreEpoch}, not {local.RestoreEpoch}.";
        }

        var cursor = remote.CursorFor(_config.NodeId);
        return cursor >= local.LastSeq
            ? null
            : $"Peer {peerNode} holds {local.DatabaseKey} through seq {cursor} of {local.LastSeq}.";
    }
}
