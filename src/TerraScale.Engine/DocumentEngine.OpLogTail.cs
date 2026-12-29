using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static readonly string RemovableTailSql = $"""
        SELECT EXISTS (
            SELECT 1 FROM _ts_oplog o
            WHERE o.seq = @horizon
              AND o.seq = (SELECT MAX(m.seq) FROM _ts_oplog m)
              AND EXISTS (SELECT 1 FROM _ts_oplog k WHERE k.seq < o.seq)
              AND o.created_at < @cutoff
              AND o.doc_id IS NOT NULL
              AND {ReplicationSchema.CompactionRemovableSql});
        """;

    private static readonly string RemoveTailSql = $"""
        DELETE FROM _ts_oplog WHERE seq IN (
            SELECT o.seq FROM _ts_oplog o
            WHERE o.seq = @horizon
              AND o.seq = (SELECT MAX(m.seq) FROM _ts_oplog m)
              AND EXISTS (SELECT 1 FROM _ts_oplog k WHERE k.seq < o.seq)
              AND NOT EXISTS (SELECT 1 FROM _ts_local_consumers c WHERE c.node_id = @node AND c.seq < o.seq)
              AND o.created_at < @cutoff
              AND o.doc_id IS NOT NULL
              AND {ReplicationSchema.CompactionRemovableSql})
        RETURNING seq;
        """;

    private const string MoveLastToTailSql = "UPDATE _ts_oplog SET seq = @tail WHERE seq = (SELECT MAX(m.seq) FROM _ts_oplog m) AND seq < @tail;";

    private readonly union RemovableTailOutcome(bool, StorageFailure);

    private static bool TailIsPassed(CompactionState state, OpLogCompactionPlan plan)
    {
        for (var i = 0; i < plan.PeerHolds.Count; i++)
        {
            if (plan.PeerHolds[i].Seq != state.LastSeq)
            {
                return false;
            }
        }

        return state.Consumer is not { } consumer || consumer.Seq >= state.LastSeq;
    }

    private static async ValueTask<RemovableTailOutcome> HasRemovableTailAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogCompactionPlan plan,
        CompactionState state,
        CancellationToken cancellationToken)
    {
        var found = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            RemovableTailSql,
            CompactionParameters(state.LastSeq, plan, []),
            static reader => reader.GetBoolean(0),
            cancellationToken).ConfigureAwait(false);
        return found switch
        {
            IReadOnlyList<bool> rows => rows.Count > 0 && rows[0],
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<CompactionBatchOutcome> ReplaceTailAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogCompactionPlan plan,
        long tail,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var flushed = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, FlushOriginWatermarksSql, [("@seqs", $"[{tail}]"), ("@now", now)], cancellationToken).ConfigureAwait(false));
        if (flushed is { } unflushed)
        {
            return unflushed;
        }

        var deleted = await SqliteAdapter.ReturningAsync(
            conn,
            tx,
            RemoveTailSql,
            CompactionParameters(tail, plan, [("@node", nodeId)]),
            static reader => reader.GetInt64(0),
            cancellationToken).ConfigureAwait(false);
        var removed = deleted switch
        {
            IReadOnlyList<long> rows => (Count: rows.Count, Failure: (StorageFailure?)null),
            SqliteUniqueViolation u => (0, new StorageFailure(u.Detail)),
            SqliteForeignKeyViolation fk => (0, new StorageFailure(fk.Detail)),
            SqliteConstraintViolation c => (0, new StorageFailure(c.Detail)),
            SqliteBusy b => (0, StorageFailure.Busy(b.Detail)),
            SqliteStorageFailure f => (0, new StorageFailure(f.Detail)),
        };
        if (removed.Failure is { } failure)
        {
            return failure;
        }

        if (removed.Count == 0)
        {
            return new CompactionBatch(0, 0, TimeSpan.Zero);
        }

        var moved = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, MoveLastToTailSql, [("@tail", tail)], cancellationToken).ConfigureAwait(false))
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, RaiseCompactedThroughSql, [("@key", CompactedThroughMetaKey), ("@seq", tail)], cancellationToken).ConfigureAwait(false));
        return moved is { } unmoved ? unmoved : new CompactionBatch(1, tail, TimeSpan.Zero);
    }
}
