using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DeletedDatabasesPruned(int Databases, int Records);

public readonly union PruneDeletedDatabasesOutcome(DeletedDatabasesPruned, StorageFailure);

public sealed partial class DocumentEngine
{
    private const int PruneDeletedBatch = 500;

    private const string PruneHorizonSql = """
        SELECT COALESCE((SELECT MAX(seq) FROM _ts_oplog), 0) - 1,
               COALESCE((SELECT MIN(seq) FROM _ts_local_consumers WHERE node_id = @node), 9223372036854775807);
        """;

    private const string PrunableDatabaseDeletesSql = $"""
        SELECT o.seq, json_extract(o.payload, '$.databaseKey'), o.hlc
        FROM _ts_oplog o
        WHERE o.collection = '{OpLogKinds.DatabaseDeleteCollection}' AND o.kind = '{OpLogKinds.DatabaseDelete}'
          AND o.seq <= @horizon AND o.created_at < @cutoff
          AND NOT EXISTS (SELECT 1 FROM _ts_pending_db_deletes p WHERE p.database_key = json_extract(o.payload, '$.databaseKey'))
          AND NOT EXISTS (
              SELECT 1 FROM _ts_dead_letters d
              WHERE d.letter_id = '{DeadLetterReasons.DatabaseNewerOps}:' || json_extract(o.payload, '$.databaseKey')
                AND d.reason_code = '{DeadLetterReasons.DatabaseNewerOps}' AND d.hlc <= o.hlc)
        ORDER BY o.seq ASC LIMIT @limit;
        """;

    private const string PrunableRecordDeletesSql = $"""
        SELECT o.seq, o.doc_id, o.hlc
        FROM _ts_oplog o
        WHERE o.collection = @collection AND o.kind = '{OpLogKinds.DocumentDelete}'
          AND o.seq <= @horizon AND o.created_at < @cutoff
          AND NOT EXISTS (SELECT 1 FROM _ts_oplog n WHERE n.collection = o.collection AND n.doc_id = o.doc_id AND n.seq <> o.seq)
        ORDER BY o.seq ASC LIMIT @limit;
        """;

    private const string DeleteTombstoneSql = "DELETE FROM _ts_db_tombstones WHERE database_key = @key AND hlc <= @hlc;";

    private const string DeleteRecordVersionSql = "DELETE FROM _ts_doc_versions WHERE collection = @collection AND doc_id = @key AND deleted = 1 AND hlc <= @hlc;";

    private const string DeleteOpSql = "DELETE FROM _ts_oplog WHERE seq = @seq;";

    private readonly record struct PrunableDelete(long Seq, string Key, long Hlc)
    {
        public bool Remade { get; init; }
    }

    private readonly record struct PruneRound(IReadOnlyList<PrunableDelete> Databases, IReadOnlyList<PrunableDelete> Records);

    private readonly union PruneRoundOutcome(PruneRound, StorageFailure);

    public async ValueTask<PruneDeletedDatabasesOutcome> PruneDeletedDatabasesAsync(
        string recordCollection,
        IReadOnlyList<OpLogPeerHold> peerHolds,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerHolds);
        if (!DatabaseExists(SystemDatabaseKey))
        {
            return new DeletedDatabasesPruned(0, 0);
        }

        var held = long.MaxValue;
        for (var i = 0; i < peerHolds.Count; i++)
        {
            held = Math.Min(held, peerHolds[i].Seq);
        }

        var databases = 0;
        var records = 0;
        while (true)
        {
            var round = await RunPruneRoundAsync(recordCollection, held, QueryCompiler.FormatTimestamp(cutoff), cancellationToken).ConfigureAwait(false);
            if (round is not PruneRound done)
            {
                return round is StorageFailure failure ? failure : new StorageFailure("The prune round gave no result.");
            }

            databases += done.Databases.Count;
            records += done.Records.Count;
            if (done.Databases.Count < PruneDeletedBatch && done.Records.Count < PruneDeletedBatch)
            {
                if (databases > 0 || records > 0)
                {
                    await VacuumAndRefreshDiskBytesAsync(SystemDatabaseKey, SqliteAdapter.DefaultIncrementalVacuumPages, cancellationToken).ConfigureAwait(false);
                }

                return new DeletedDatabasesPruned(databases, records);
            }
        }
    }

    private async ValueTask<PruneRoundOutcome> RunPruneRoundAsync(string collection, long held, string cutoff, CancellationToken cancellationToken)
    {
        PruneRoundOutcome outcome = new StorageFailure("The prune round did not run.");
        var failed = await WithSystemConnectionAsync(
            async conn =>
            {
                outcome = await PruneRoundAsync(conn, collection, held, cutoff, cancellationToken).ConfigureAwait(false);
                return outcome is StorageFailure failure ? failure : null;
            },
            cancellationToken).ConfigureAwait(false);
        if (failed is { } stopped)
        {
            return stopped;
        }

        if (outcome is PruneRound { Databases: var databases } && _hot.Peek(SystemDatabaseKey) is { } slot)
        {
            for (var i = 0; i < databases.Count; i++)
            {
                if (!databases[i].Remade)
                {
                    slot.RemoveTombstone(databases[i].Key, databases[i].Hlc);
                }
            }
        }

        return outcome;
    }

    private async ValueTask<PruneRoundOutcome> PruneRoundAsync(SqliteConnection conn, string collection, long held, string cutoff, CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        var bounds = await SqliteAdapter.QueryAsync(
            conn, tx, PruneHorizonSql, [("@node", nodeId)], static reader => Math.Min(reader.GetInt64(0), reader.GetInt64(1)), cancellationToken).ConfigureAwait(false);
        if (bounds is not IReadOnlyList<long> { Count: > 0 } found)
        {
            return await StopPruneAsync(tx, QueryFailure(bounds)).ConfigureAwait(false);
        }

        List<(string Name, object? Value)> window = [("@horizon", Math.Min(held, found[0])), ("@cutoff", cutoff), ("@limit", PruneDeletedBatch), ("@collection", collection)];
        var databaseRows = await SqliteAdapter.QueryAsync(conn, tx, PrunableDatabaseDeletesSql, window, ReadPrunable, cancellationToken).ConfigureAwait(false);
        var recordRows = await SqliteAdapter.QueryAsync(conn, tx, PrunableRecordDeletesSql, window, ReadPrunable, cancellationToken).ConfigureAwait(false);
        if (databaseRows is not IReadOnlyList<PrunableDelete> deletes)
        {
            return await StopPruneAsync(tx, QueryFailure(databaseRows)).ConfigureAwait(false);
        }

        IReadOnlyList<PrunableDelete> databases = [.. deletes.Select(row => row with { Remade = DatabaseExists(row.Key) })];

        if (recordRows is not IReadOnlyList<PrunableDelete> records)
        {
            return await StopPruneAsync(tx, QueryFailure(recordRows)).ConfigureAwait(false);
        }

        if (databases.Count + records.Count == 0)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new PruneRound(databases, records);
        }

        var seqs = $"[{string.Join(',', databases.Concat(records).Select(static row => row.Seq))}]";
        var highest = databases.Concat(records).Max(static row => row.Seq);
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var written = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, FlushOriginWatermarksSql, [("@seqs", seqs), ("@now", now)], cancellationToken).ConfigureAwait(false))
            ?? await PruneRowsAsync(conn, tx, databases, DeleteTombstoneSql, collection, cancellationToken).ConfigureAwait(false)
            ?? await PruneRowsAsync(conn, tx, records, DeleteRecordVersionSql, collection, cancellationToken).ConfigureAwait(false)
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, RaiseCompactedThroughSql, [("@key", CompactedThroughMetaKey), ("@seq", highest)], cancellationToken).ConfigureAwait(false));
        if (written is { } failure)
        {
            return await StopPruneAsync(tx, failure).ConfigureAwait(false);
        }

        return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } uncommitted
            ? uncommitted
            : new PruneRound(databases, records);
    }

    private static async ValueTask<StorageFailure?> PruneRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<PrunableDelete> rows,
        string sql,
        string collection,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var failure = (rows[i].Remade
                    ? null
                    : MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, sql, [("@key", rows[i].Key), ("@hlc", rows[i].Hlc), ("@collection", collection)], cancellationToken).ConfigureAwait(false)))
                ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, DeleteOpSql, [("@seq", rows[i].Seq)], cancellationToken).ConfigureAwait(false));
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }

    private static PrunableDelete ReadPrunable(SqliteDataReader reader) => new(reader.GetInt64(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1), reader.GetInt64(2));

    private static StorageFailure QueryFailure<T>(SqliteQueryOutcome<T> outcome) => outcome switch
    {
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
        IReadOnlyList<T> => new StorageFailure("The query returned no row."),
    };

    private static async ValueTask<PruneRoundOutcome> StopPruneAsync(SqliteTransaction tx, StorageFailure failure)
    {
        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
        return failure;
    }
}
