using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly union DisplacedUniquesCheckOutcome(bool, StorageFailure);

internal static partial class OpLogApplier
{
    internal const string DisplacedUniquesMetaKey = "has_displaced_uniques";

    internal const string MarkDisplacedUniquesSql = """
        INSERT INTO _ts_meta (key, value) VALUES ('has_displaced_uniques', '1')
        ON CONFLICT(key) DO UPDATE SET value = '1';
        """;

    private const string ProbeDisplacedUniquesSql = """
        SELECT CASE
            WHEN EXISTS (SELECT 1 FROM _ts_meta WHERE key = 'has_displaced_uniques' AND value = '1') THEN 1
            WHEN EXISTS (SELECT 1 FROM _ts_oplog WHERE superseded = 1) THEN 1
            WHEN EXISTS (
                SELECT 1 FROM _ts_doc_versions v
                WHERE v.deleted = 1
                  AND (v.origin_node <> (SELECT MIN(origin_node) FROM _ts_oplog)
                    OR v.origin_node <> (SELECT MAX(origin_node) FROM _ts_oplog))
            ) THEN 1
            ELSE 0
        END;
        """;

    internal static async ValueTask<DisplacedUniquesCheckOutcome> HasDisplacedUniquesAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        DbLeaseSlot? slot,
        CancellationToken cancellationToken)
    {
        if (slot is not null)
        {
            var cached = slot.DisplacedUniquesState;
            if (cached == 1)
            {
                return false;
            }
            if (cached == 2)
            {
                return true;
            }
        }

        var probe = await SqliteAdapter.ScalarAsync(conn, tx, ProbeDisplacedUniquesSql, [], cancellationToken).ConfigureAwait(false);
        return probe switch
        {
            SqliteScalarValue { Value: long flag } => CacheDisplacedState(slot, flag != 0),
            SqliteScalarValue => CacheDisplacedState(slot, false),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static bool CacheDisplacedState(DbLeaseSlot? slot, bool present)
    {
        slot?.SetDisplacedUniquesState(present ? 2 : 1);
        return present;
    }

    internal static async ValueTask<SqliteWriteOutcome> MarkDisplacedUniquesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CancellationToken cancellationToken)
    {
        var marked = await SqliteAdapter.ExecuteAsync(conn, tx, MarkDisplacedUniquesSql, [], cancellationToken).ConfigureAwait(false);
        if (marked is int)
        {
            slot?.MarkDisplacedUniquesPresent();
        }

        return marked;
    }

    internal static bool HasUniqueGroups(CollectionDefinition schema) => UniqueFieldGroups(schema).Count > 0;

    internal static ValueTask<DisplacedReadOutcome> CaptureUniqueValuesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken) =>
        ReadDisplacedAsync(conn, tx, schema, id, cancellationToken);

    internal static ValueTask<ReinstateOutcome> ReinstateReleasedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        DisplacedRow previous,
        string excludeId,
        string now,
        CancellationToken cancellationToken) =>
        ReinstateReleasedAsync(conn, tx, schemas: null, schema, previous, excludeId, now, cancellationToken);

    internal static async ValueTask<ReinstateOutcome> ReinstateReleasedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition>? schemas,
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

        if (schemas is not null)
        {
            return await ReinstateDisplacedAsync(conn, tx, schemas, schema, excludeId, [row], 1, now, cancellationToken).ConfigureAwait(false);
        }

        var loaded = await DocumentEngine.LoadSchemasAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            Dictionary<string, CollectionDefinition> loadedSchemas =>
                await ReinstateDisplacedAsync(conn, tx, loadedSchemas, schema, excludeId, [row], 1, now, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    internal static ValueTask<ReinstateOutcome> ReplayReleasedCandidatesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IReadOnlyList<OpLogEntry> candidates,
        ReplayTally tally,
        string now,
        CancellationToken cancellationToken) =>
        ReplayCandidatesAsync(conn, tx, schemas, schema, candidates, 1, now, cancellationToken, tally);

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
            var (extra, failure) = released switch
            {
                DisplacedRow { Groups.Count: > 0 } row => ((DisplacedRow?)row, (StorageFailure?)null),
                DisplacedRow => (null, null),
                StorageFailure f => (null, f),
            };
            if (failure is { } failed)
            {
                return failed;
            }

            if (extra is { } added)
            {
                (displaced ??= []).Add(added);
            }
        }

        return await FinishUpsertAsync(conn, tx, schemas, schema, entry, incomingId, displaced, evicted, replayDepth, now, cancellationToken).ConfigureAwait(false);
    }
}
