using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed record InventoryQuery(string? Key, long ModifiedSinceMs, string? After, int Limit)
{
    public static InventoryQuery ForKey(string databaseKey) => new(databaseKey, 0, null, 1);

    public static InventoryQuery Page(long modifiedSinceMs, string? after, int limit) => new(null, modifiedSinceMs, after, limit);

    public string ToRelativePath() => Key is { } key
        ? $"internal/replication/inventory?key={Uri.EscapeDataString(key)}"
        : string.Create(
            CultureInfo.InvariantCulture,
            $"internal/replication/inventory?since={ModifiedSinceMs}&limit={Limit}{(After is { } after ? $"&after={Uri.EscapeDataString(after)}" : string.Empty)}");
}

public readonly record struct InventoryAbsent(string DatabaseKey);

public readonly union DatabaseDescribeOutcome(DatabaseReplicationSummary, InventoryAbsent, StorageFailure);

public readonly union InventoryOutcome(ReplicationInventoryResponse, StorageFailure);

public readonly record struct PeersConfirmed(long ThroughSeq);

public readonly record struct PeersUnconfirmed(string Reason);

public readonly union PeerConfirmationOutcome(PeersConfirmed, PeersUnconfirmed);

public sealed partial class ReplicationCoordinator
{
    public const int MaxInventoryPage = 256;

    public async ValueTask<InventoryOutcome> GetInventoryAsync(InventoryQuery query, CancellationToken cancellationToken)
    {
        var scannedAt = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        if (query.Key is { } key)
        {
            var described = await DescribeDatabaseAsync(key, cancellationToken);
            return described switch
            {
                DatabaseReplicationSummary summary => new ReplicationInventoryResponse(_config.NodeId, scannedAt, [summary], null),
                InventoryAbsent => new ReplicationInventoryResponse(_config.NodeId, scannedAt, [], null),
                StorageFailure failure => failure,
            };
        }

        var keys = ListModifiedDatabases(query.ModifiedSinceMs, query.After);
        var limit = Math.Clamp(query.Limit, 1, MaxInventoryPage);
        var summaries = new List<DatabaseReplicationSummary>(Math.Min(limit, keys.Count));
        var index = 0;
        for (; index < keys.Count && summaries.Count < limit; index++)
        {
            var described = await DescribeDatabaseAsync(keys[index], cancellationToken);
            switch (described)
            {
                case DatabaseReplicationSummary summary:
                    summaries.Add(summary);
                    break;
                case InventoryAbsent:
                    break;
                case StorageFailure failure when index == 0:
                    return failure;
                case StorageFailure:
                    return new ReplicationInventoryResponse(_config.NodeId, scannedAt, summaries, keys[index - 1]);
            }
        }

        var next = index < keys.Count ? keys[index - 1] : null;
        return new ReplicationInventoryResponse(_config.NodeId, scannedAt, summaries, next);
    }

    public async ValueTask<PeerConfirmationOutcome> ConfirmPeersHoldAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var local = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        if (local is not DatabaseReplicationSummary summary)
        {
            return new PeersUnconfirmed($"The local replication summary of {databaseKey} is unreadable.");
        }

        if (summary.LastSeq > 0)
        {
            var peers = _discovery.GetPeers();
            var answers = new string?[peers.Count];
            await Parallel.ForAsync(
                0,
                peers.Count,
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
                async (i, token) => answers[i] = await ConfirmPeerAsync(peers[i], summary, token));
            for (var i = 0; i < answers.Length; i++)
            {
                if (answers[i] is { } reason)
                {
                    return new PeersUnconfirmed(reason);
                }
            }
        }

        var record = new ColdCursorRecord(summary.LastSeq, summary.MaxHlc, summary.RestoreEpoch, summary.PeerCursors);
        return _ledger.WriteCold(databaseKey, record)
            ? new PeersConfirmed(summary.LastSeq)
            : new PeersUnconfirmed($"The cold cursor record of {databaseKey} could not be written.");
    }

    private async ValueTask<string?> ConfirmPeerAsync(PeerDescriptor peer, DatabaseReplicationSummary local, CancellationToken cancellationToken)
    {
        var answered = await _client.GetInventoryAsync(peer, InventoryQuery.ForKey(local.DatabaseKey), cancellationToken);
        return answered switch
        {
            ReplicationInventoryResponse response when string.Equals(response.Node, peer.Node, StringComparison.Ordinal) =>
                CompareConfirmation(peer.Node, local, FindSummary(response.Databases, local.DatabaseKey)),
            ReplicationInventoryResponse response => $"Peer {peer.Node} answered as {response.Node}.",
            PeerUnreachable unreachable => NoteUnreachable(peer, unreachable),
            PeerRejected rejected => NoteRejected(peer, rejected),
        };
    }

    private string NoteUnreachable(PeerDescriptor peer, PeerUnreachable unreachable)
    {
        _discovery.Record(peer.Node, unreachable.Reason);
        return $"Peer {peer.Node} is unreachable: {unreachable.Reason}";
    }

    private string NoteRejected(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return $"Peer {peer.Node} rejected the request: {Describe(rejected)}";
    }

    private string? CompareConfirmation(string peerNode, DatabaseReplicationSummary local, DatabaseReplicationSummary? remote)
    {
        if (remote is null)
        {
            return $"Peer {peerNode} does not hold {local.DatabaseKey}.";
        }

        if (remote.RestoreEpoch != local.RestoreEpoch)
        {
            return $"Peer {peerNode} is at restore epoch {remote.RestoreEpoch}, not {local.RestoreEpoch}.";
        }

        var cursor = CursorFor(remote.PeerCursors, _config.NodeId);
        return cursor >= local.LastSeq
            ? null
            : $"Peer {peerNode} holds {local.DatabaseKey} through seq {cursor} of {local.LastSeq}.";
    }

    private async ValueTask<DatabaseDescribeOutcome> DescribeDatabaseAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!IsReplicableDatabaseKey(databaseKey))
        {
            return new InventoryAbsent(databaseKey);
        }

        if (_engine.DatabaseExists(databaseKey))
        {
            var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
            return summary switch
            {
                DatabaseReplicationSummary found => found,
                StorageFailure failure => failure,
            };
        }

        return _ledger.ReadCold(databaseKey) is { } cold
            ? new DatabaseReplicationSummary(databaseKey, cold.LastSeq, cold.MaxHlc, cold.PeerCursors) { RestoreEpoch = cold.RestoreEpoch }
            : new InventoryAbsent(databaseKey);
    }

    private List<string> ListModifiedDatabases(long modifiedSinceMs, string? after)
    {
        var cutoff = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, modifiedSinceMs)).UtcDateTime;
        var keys = new List<string>();
        foreach (var (databaseKey, lastWriteUtc) in _engine.EnumerateDatabaseFiles())
        {
            if (lastWriteUtc >= cutoff
                && IsReplicableDatabaseKey(databaseKey)
                && (after is null || string.CompareOrdinal(databaseKey, after) > 0))
            {
                keys.Add(databaseKey);
            }
        }

        keys.Sort(StringComparer.Ordinal);
        var unique = 0;
        for (var i = 0; i < keys.Count; i++)
        {
            if (unique == 0 || !string.Equals(keys[unique - 1], keys[i], StringComparison.Ordinal))
            {
                keys[unique++] = keys[i];
            }
        }

        keys.RemoveRange(unique, keys.Count - unique);
        return keys;
    }

    private static DatabaseReplicationSummary? FindSummary(IReadOnlyList<DatabaseReplicationSummary> databases, string databaseKey)
    {
        for (var i = 0; i < databases.Count; i++)
        {
            if (string.Equals(databases[i].DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                return databases[i];
            }
        }

        return null;
    }

    private static long CursorFor(IReadOnlyList<PeerCursor> cursors, string node)
    {
        for (var i = 0; i < cursors.Count; i++)
        {
            if (string.Equals(cursors[i].PeerNode, node, StringComparison.Ordinal))
            {
                return cursors[i].LastSeq;
            }
        }

        return -1;
    }
}
