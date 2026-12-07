using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    internal static bool HasUniqueGroups(CollectionDefinition schema) => UniqueFieldGroups(schema).Count > 0;

    internal static ValueTask<DisplacedReadOutcome> CaptureUniqueValuesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken) =>
        ReadDisplacedAsync(conn, tx, schema, id, cancellationToken);

    internal static async ValueTask<ReinstateOutcome> ReinstateReleasedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        DisplacedRow previous,
        string excludeId,
        string now,
        CancellationToken cancellationToken)
    {
        var released = await ReleasedGroupsAsync(conn, tx, schema, previous, cancellationToken).ConfigureAwait(false);
        var row = released switch
        {
            DisplacedRow found => found,
            StorageFailure => null,
        };
        if (row is null)
        {
            return released switch
            {
                StorageFailure f => f,
                DisplacedRow => new RowsReinstated(0),
            };
        }

        if (row.Groups.Count == 0)
        {
            return new RowsReinstated(0);
        }

        var loaded = await DocumentEngine.LoadSchemasAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            Dictionary<string, CollectionDefinition> schemas =>
                await ReinstateDisplacedAsync(conn, tx, schemas, schema, excludeId, [row], 1, now, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<DisplacedReadOutcome> ReleasedGroupsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        DisplacedRow previous,
        CancellationToken cancellationToken)
    {
        if (previous.Groups.Count == 0)
        {
            return previous;
        }

        var current = await ReadDisplacedAsync(conn, tx, schema, previous.Id, cancellationToken).ConfigureAwait(false);
        return current switch
        {
            DisplacedRow now => new DisplacedRow(previous.Id, ChangedGroups(previous.Groups, now.Groups)),
            StorageFailure f => f,
        };
    }

    private static List<DisplacedGroup> ChangedGroups(IReadOnlyList<DisplacedGroup> before, IReadOnlyList<DisplacedGroup> after)
    {
        var changed = new List<DisplacedGroup>(before.Count);
        for (var i = 0; i < before.Count; i++)
        {
            var kept = false;
            for (var j = 0; j < after.Count && !kept; j++)
            {
                kept = SameGroup(before[i], after[j]);
            }

            if (!kept)
            {
                changed.Add(before[i]);
            }
        }

        return changed;
    }

    private static bool SameGroup(DisplacedGroup left, DisplacedGroup right)
    {
        if (left.Fields.Count != right.Fields.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Fields.Count; i++)
        {
            if (!string.Equals(left.Fields[i], right.Fields[i], StringComparison.Ordinal) || !Equals(left.Values[i], right.Values[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static async ValueTask<ApplyRemoteOpOutcome> FinishWithReleasedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        DisplacedRow? previous,
        List<DisplacedRow>? displaced,
        int replayDepth,
        string now,
        CancellationToken cancellationToken)
    {
        var evicted = displaced is { Count: > 0 };
        if (previous is { Groups.Count: > 0 } before)
        {
            var released = await ReleasedGroupsAsync(conn, tx, schema, before, cancellationToken).ConfigureAwait(false);
            switch (released)
            {
                case StorageFailure f:
                    return f;
                case DisplacedRow { Groups.Count: > 0 } row:
                    (displaced ??= []).Add(row);
                    break;
                case DisplacedRow:
                    break;
            }
        }

        return await FinishUpsertAsync(conn, tx, schemas, schema, entry, incomingId, displaced, evicted, replayDepth, now, cancellationToken).ConfigureAwait(false);
    }
}
