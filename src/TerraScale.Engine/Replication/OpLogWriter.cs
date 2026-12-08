using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly union OpLogAppendOutcome(
    OpLogEntry,
    SqliteUniqueViolation,
    SqliteForeignKeyViolation,
    SqliteConstraintViolation,
    SqliteBusy,
    SqliteStorageFailure);

internal readonly record struct PendingOp(
    string Kind,
    string Collection,
    string? DocId,
    string Payload,
    long Hlc = 0);

internal static class OpLogWriter
{
    private const string InsertOpLogSql = """
        INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin)
        VALUES (@opId, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt, @epochHlc, @epochOrigin)
        RETURNING seq;
        """;

    private const string InsertOpLogPositionalSql = """
        INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin)
        VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10);
        """;

    private const string UpsertDocVersionSql = """
        INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted)
        VALUES (@collection, @docId, @hlc, @origin, @deleted)
        ON CONFLICT(collection, doc_id) DO UPDATE SET
            hlc = excluded.hlc,
            origin_node = excluded.origin_node,
            deleted = excluded.deleted;
        """;

    private const string UpsertDocVersionPositionalSql = """
        INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted)
        VALUES (?1, ?2, ?3, ?4, ?5)
        ON CONFLICT(collection, doc_id) DO UPDATE SET
            hlc = excluded.hlc,
            origin_node = excluded.origin_node,
            deleted = excluded.deleted;
        """;

    private const string UpsertWatermarkSql = """
        INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at)
        VALUES (@origin, @seq, @hlc, @now)
        ON CONFLICT(origin_node) DO UPDATE SET
            max_seq = MAX(max_seq, excluded.max_seq),
            max_hlc = MAX(max_hlc, excluded.max_hlc),
            updated_at = excluded.updated_at;
        """;

    private const string UpsertWatermarkPositionalSql = """
        INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at)
        VALUES (?1, ?2, ?3, ?4)
        ON CONFLICT(origin_node) DO UPDATE SET
            max_seq = MAX(max_seq, excluded.max_seq),
            max_hlc = MAX(max_hlc, excluded.max_hlc),
            updated_at = excluded.updated_at;
        """;

    public static OpLogEntry CreateLocal(
        string nodeId,
        long hlc,
        string kind,
        string collection,
        string? docId,
        string payload,
        string createdAt,
        TimeProvider timeProvider) =>
        new(0, Ulid.NewUlid(timeProvider.GetUtcNow()).ToString(), nodeId, hlc, kind, collection, docId, payload, createdAt);

    public static SqliteWriteOutcome AppendLocalBatch(
        SqliteConnection conn,
        SqliteTransaction tx,
        string nodeId,
        HybridLogicalClock clock,
        IReadOnlyList<PendingOp> ops,
        IReadOnlyList<CollectionEpoch> epochs,
        string now,
        TimeProvider timeProvider,
        List<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        _ = tx;
        if (ops.Count == 0)
        {
            return 0;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var db = SqliteRaw.GetHandle(conn);
        var utcNow = timeProvider.GetUtcNow();
        CachedStatementLease docVersionLease = default;
        CachedStatementLease opLogLease = default;
        CachedStatementLease watermarkLease = default;
        var docVersionHealthy = false;
        var opLogHealthy = false;
        var watermarkHealthy = false;

        try
        {
            if (SqliteRaw.RentOpLogStatement(db, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out opLogLease) is { } opPrepErr)
            {
                return opPrepErr;
            }

            var opLogStmt = opLogLease.Stmt!;
            raw.sqlite3_bind_text(opLogStmt, 2, nodeId);
            raw.sqlite3_bind_text(opLogStmt, 8, now);

            long maxSeq = 0;
            long maxHlc = 0;
            string? lastCollection = null;
            string? lastKind = null;
            string? lastDvCollection = null;
            long lastDvDeleted = -1;

            for (var i = 0; i < ops.Count; i++)
            {
                if ((i & 31) == 0 && i > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var op = ops[i];
                var hlc = op.Hlc > 0 ? op.Hlc : clock.Next();
                var opId = Ulid.NewUlid(utcNow).ToString();

                if (op.DocId is { } docId)
                {
                    if (docVersionLease.Stmt is null)
                    {
                        if (SqliteRaw.RentOpLogStatement(db, OpLogStmtSlot.UpsertDocVersion, UpsertDocVersionPositionalSql, out docVersionLease) is { } dvPrepErr)
                        {
                            return dvPrepErr;
                        }

                        raw.sqlite3_bind_text(docVersionLease.Stmt!, 4, nodeId);
                    }

                    var docVersionStmt = docVersionLease.Stmt!;
                    var deleted = string.Equals(op.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal) ? 1L : 0L;
                    if (!ReferenceEquals(lastDvCollection, op.Collection) && !string.Equals(lastDvCollection, op.Collection, StringComparison.Ordinal))
                    {
                        raw.sqlite3_bind_text(docVersionStmt, 1, op.Collection);
                        lastDvCollection = op.Collection;
                    }
                    raw.sqlite3_bind_text(docVersionStmt, 2, docId);
                    raw.sqlite3_bind_int64(docVersionStmt, 3, hlc);
                    if (lastDvDeleted != deleted)
                    {
                        raw.sqlite3_bind_int64(docVersionStmt, 5, deleted);
                        lastDvDeleted = deleted;
                    }

                    if (SqliteRaw.StepDone(db, docVersionStmt) is { } dvStepErr)
                    {
                        return dvStepErr;
                    }

                    raw.sqlite3_reset(docVersionStmt);
                }

                raw.sqlite3_bind_text(opLogStmt, 1, opId);
                raw.sqlite3_bind_int64(opLogStmt, 3, hlc);
                if (!ReferenceEquals(lastKind, op.Kind) && !string.Equals(lastKind, op.Kind, StringComparison.Ordinal))
                {
                    raw.sqlite3_bind_text(opLogStmt, 4, op.Kind);
                    lastKind = op.Kind;
                }
                if (!ReferenceEquals(lastCollection, op.Collection) && !string.Equals(lastCollection, op.Collection, StringComparison.Ordinal))
                {
                    raw.sqlite3_bind_text(opLogStmt, 5, op.Collection);
                    lastCollection = op.Collection;
                }
                if (op.DocId is { } id)
                {
                    raw.sqlite3_bind_text(opLogStmt, 6, id);
                }
                else
                {
                    raw.sqlite3_bind_null(opLogStmt, 6);
                }
                raw.sqlite3_bind_text(opLogStmt, 7, op.Payload);
                var epoch = epochs[i];
                raw.sqlite3_bind_int64(opLogStmt, 9, epoch.Hlc);
                raw.sqlite3_bind_text(opLogStmt, 10, epoch.OriginNode);

                if (SqliteRaw.StepDone(db, opLogStmt) is { } opStepErr)
                {
                    return opStepErr;
                }

                var seq = raw.sqlite3_last_insert_rowid(db);
                raw.sqlite3_reset(opLogStmt);

                if (seq > maxSeq)
                {
                    maxSeq = seq;
                }
                if (hlc > maxHlc)
                {
                    maxHlc = hlc;
                }

                entries.Add(new OpLogEntry(seq, opId, nodeId, hlc, op.Kind, op.Collection, op.DocId, op.Payload, now) { Epoch = epoch });
            }

            docVersionHealthy = true;
            opLogHealthy = true;

            if (SqliteRaw.RentOpLogStatement(db, OpLogStmtSlot.UpsertWatermark, UpsertWatermarkPositionalSql, out watermarkLease) is { } wmPrepErr)
            {
                return wmPrepErr;
            }

            var watermarkStmt = watermarkLease.Stmt!;
            raw.sqlite3_bind_text(watermarkStmt, 1, nodeId);
            raw.sqlite3_bind_int64(watermarkStmt, 2, maxSeq);
            raw.sqlite3_bind_int64(watermarkStmt, 3, maxHlc);
            raw.sqlite3_bind_text(watermarkStmt, 4, now);
            if (SqliteRaw.StepDone(db, watermarkStmt) is { } wmStepErr)
            {
                return wmStepErr;
            }

            watermarkHealthy = true;
            return entries.Count;
        }
        finally
        {
            watermarkLease.Return(watermarkHealthy);
            opLogLease.Return(opLogHealthy);
            docVersionLease.Return(docVersionHealthy);
        }
    }

    public static async ValueTask<OpLogAppendOutcome> AppendAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var inserted = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            InsertOpLogSql,
            [
                ("@opId", entry.OpId),
                ("@origin", entry.OriginNode),
                ("@hlc", entry.Hlc),
                ("@kind", entry.Kind),
                ("@collection", entry.Collection),
                ("@docId", entry.DocId),
                ("@payload", entry.Payload),
                ("@createdAt", entry.CreatedAt),
                ("@epochHlc", entry.Epoch?.Hlc),
                ("@epochOrigin", entry.Epoch?.OriginNode),
            ],
            cancellationToken).ConfigureAwait(false);

        return inserted switch
        {
            SqliteScalarValue { Value: long seq } => await WakeDropWaitersAsync(conn, tx, entry with { Seq = seq }, now, cancellationToken).ConfigureAwait(false),
            SqliteScalarValue => new SqliteStorageFailure("Op log insert did not return a sequence number."),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    public static ValueTask<SqliteWriteOutcome> UpsertDocVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string docId,
        long hlc,
        string originNode,
        bool deleted,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            UpsertDocVersionSql,
            [
                ("@collection", collection),
                ("@docId", docId),
                ("@hlc", hlc),
                ("@origin", originNode),
                ("@deleted", deleted ? 1L : 0L),
            ],
            cancellationToken);

    public static ValueTask<SqliteWriteOutcome> ClearDocVersionsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "DELETE FROM _ts_doc_versions WHERE collection = @collection;",
            [("@collection", collection)],
            cancellationToken);

    public static ValueTask<SqliteWriteOutcome> RecordOriginHlcAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string originNode,
        long hlc,
        string now,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            UpsertWatermarkSql,
            [("@origin", originNode), ("@seq", 0L), ("@hlc", hlc), ("@now", now)],
            cancellationToken);

    public static ValueTask<SqliteWriteOutcome> UpsertPeerCursorAsync(
        SqliteConnection conn,
        string peerNode,
        long lastSeq,
        string now,
        CancellationToken cancellationToken) =>
        UpsertPeerCursorAsync(conn, transaction: null, peerNode, lastSeq, now, cancellationToken);

    public static ValueTask<SqliteWriteOutcome> UpsertPeerCursorAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        string peerNode,
        long lastSeq,
        string now,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            transaction,
            """
            INSERT INTO _ts_peer_cursors (peer_node, last_seq, updated_at)
            VALUES (@peer, @seq, @now)
            ON CONFLICT(peer_node) DO UPDATE SET
                last_seq = MAX(last_seq, excluded.last_seq),
                updated_at = excluded.updated_at;
            """,
            [("@peer", peerNode), ("@seq", lastSeq), ("@now", now)],
            cancellationToken);

    public static string DropWaitKey(string collection) => $"drop:{collection}";

    private static async ValueTask<OpLogAppendOutcome> WakeDropWaitersAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry recorded,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(recorded.Kind, OpLogKinds.CollectionDrop, StringComparison.Ordinal))
        {
            return await UpdateWatermarkAsync(conn, tx, recorded, now, cancellationToken).ConfigureAwait(false);
        }

        var woken = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            """
            UPDATE _ts_deferred_ops SET wait_key = '', next_attempt_at = @now
            WHERE collection = @collection AND epoch_hlc IS NOT NULL
              AND (epoch_hlc, epoch_origin) <= (@hlc, @origin)
              AND (wait_key <> '' OR next_attempt_at > @now);
            """,
            [("@now", now), ("@collection", recorded.Collection), ("@hlc", recorded.Hlc), ("@origin", recorded.OriginNode)],
            cancellationToken).ConfigureAwait(false);
        return woken switch
        {
            int => await UpdateWatermarkAsync(conn, tx, recorded, now, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<OpLogAppendOutcome> UpdateWatermarkAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry recorded,
        string now,
        CancellationToken cancellationToken)
    {
        var updated = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            UpsertWatermarkSql,
            [("@origin", recorded.OriginNode), ("@seq", recorded.Seq), ("@hlc", recorded.Hlc), ("@now", now)],
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            int => recorded,
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }
}
