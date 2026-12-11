using System.Runtime.CompilerServices;
using System.Text;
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
    long Hlc = 0,
    byte[]? PayloadUtf8 = null);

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

    public static OpLogEntry CreateLocal(
        string nodeId,
        long hlc,
        string kind,
        string collection,
        string? docId,
        string payload,
        string createdAt,
        TimeProvider timeProvider) =>
        new(0, FastUlid.NewString(timeProvider.GetUtcNow()), nodeId, hlc, kind, collection, docId, payload, createdAt);

    public static string ResolvePayloadText(in PendingOp op) =>
        op.Payload.Length > 0 || op.PayloadUtf8 is null ? op.Payload : Encoding.UTF8.GetString(op.PayloadUtf8);

    public static OpLogEntry CreateTransientEntry(
        string nodeId,
        HybridLogicalClock clock,
        in PendingOp op,
        CollectionEpoch epoch,
        string now,
        TimeProvider timeProvider)
    {
        var hlc = op.Hlc > 0 ? op.Hlc : clock.Next();
        var opId = FastUlid.NewString(timeProvider.GetUtcNow());
        return new OpLogEntry(0, opId, nodeId, hlc, op.Kind, op.Collection, op.DocId, ResolvePayloadText(in op), now) { Epoch = epoch };
    }

    public static List<OpLogEntry> CreateTransientEntries(
        string nodeId,
        HybridLogicalClock clock,
        IReadOnlyList<PendingOp> ops,
        CollectionEpoch singleEpoch,
        IReadOnlyList<CollectionEpoch>? epochs,
        string now,
        TimeProvider timeProvider)
    {
        var utcNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var entries = new List<OpLogEntry>(ops.Count);
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var hlc = op.Hlc > 0 ? op.Hlc : clock.Next();
            var opId = FastUlid.NewString(utcNowMs);
            var epoch = epochs is not null ? epochs[i] : singleEpoch;
            entries.Add(new OpLogEntry(0, opId, nodeId, hlc, op.Kind, op.Collection, op.DocId, ResolvePayloadText(in op), now) { Epoch = epoch });
        }

        return entries;
    }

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
        var db = SqliteRaw.GetHandle(conn);
        return AppendLocalBatchRaw(
            db,
            SqliteAdapter.GetPooledHandleState(db),
            nodeId,
            clock,
            ops,
            CollectionEpoch.None,
            epochs,
            now,
            timeProvider,
            entries,
            out _,
            out _,
            cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindText(sqlite3_stmt stmt, nint pStmt, int idx, string value)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindText(pStmt, idx, value); }
        else { raw.sqlite3_bind_text(stmt, idx, value); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindInt64(sqlite3_stmt stmt, nint pStmt, int idx, long value)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindInt64(pStmt, idx, value); }
        else { raw.sqlite3_bind_int64(stmt, idx, value); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindNull(sqlite3_stmt stmt, nint pStmt, int idx)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindNull(pStmt, idx); }
        else { raw.sqlite3_bind_null(stmt, idx); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindUtf8(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> utf8)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindUtf8(pStmt, idx, utf8); }
        else { SqliteRaw.BindUtf8(stmt, idx, utf8); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SqliteWriteOutcome? StepDone(sqlite3 db, sqlite3_stmt stmt, nint pStmt)
    {
        var rc = pStmt != 0 ? NativeSqlite.Step(pStmt) : raw.sqlite3_step(stmt);
        return rc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, rc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ResetStmt(sqlite3_stmt stmt, nint pStmt) =>
        (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LastInsertRowid(sqlite3 db, nint pDb) =>
        pDb != 0 ? NativeSqlite.LastInsertRowid(pDb) : raw.sqlite3_last_insert_rowid(db);

    public static SqliteWriteOutcome AppendLocalSingleRaw(
        sqlite3 db,
        RawHandleState? state,
        string nodeId,
        HybridLogicalClock clock,
        in PendingOp op,
        CollectionEpoch epoch,
        string now,
        TimeProvider timeProvider,
        List<OpLogEntry>? entries,
        out long seq,
        out long hlc,
        CancellationToken cancellationToken)
    {
        seq = 0;
        hlc = 0;
        cancellationToken.ThrowIfCancellationRequested();

        hlc = op.Hlc > 0 ? op.Hlc : clock.Next();
        var opId = FastUlid.NewString(timeProvider.GetUtcNow());
        var useNative = NativeSqlite.IsAvailable;
        var dbAdded = false;
        nint pDb = 0;
        try
        {
            if (useNative)
            {
                if (state is { DbPtr: > 0 } s)
                {
                    pDb = s.DbPtr;
                }
                else
                {
                    db.DangerousAddRef(ref dbAdded);
                    pDb = db.DangerousGetHandle();
                }
            }

            if (op.DocId is { } docId)
            {
                if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.UpsertDocVersion, UpsertDocVersionPositionalSql, out var dvLease, skipClearBindings: true) is { } dvPrepErr)
                {
                    return dvPrepErr;
                }

                var dvHealthy = false;
                var dvAdded = false;
                var pDv = dvLease.StmtPtr;
                try
                {
                    var dvStmt = dvLease.Stmt!;
                    if (pDv == 0 && useNative)
                    {
                        dvStmt.DangerousAddRef(ref dvAdded);
                        pDv = dvStmt.DangerousGetHandle();
                    }

                    BindText(dvStmt, pDv, 1, op.Collection);
                    BindText(dvStmt, pDv, 2, docId);
                    BindInt64(dvStmt, pDv, 3, hlc);
                    BindText(dvStmt, pDv, 4, nodeId);
                    BindInt64(dvStmt, pDv, 5, string.Equals(op.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal) ? 1L : 0L);
                    if (StepDone(db, dvStmt, pDv) is { } dvStepErr) { return dvStepErr; }

                    dvHealthy = pDv == 0 || NativeSqlite.Reset(pDv) == raw.SQLITE_OK;
                }
                finally
                {
                    if (dvAdded) { dvLease.Stmt!.DangerousRelease(); }
                    dvLease.Return(dvHealthy, alreadyReset: dvHealthy && pDv != 0);
                }
            }

            if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out var opLogLease, skipClearBindings: true) is { } opPrepErr)
            {
                return opPrepErr;
            }

            var opLogHealthy = false;
            var opLogAdded = false;
            var pOpLog = opLogLease.StmtPtr;
            try
            {
                var opLogStmt = opLogLease.Stmt!;
                if (pOpLog == 0 && useNative)
                {
                    opLogStmt.DangerousAddRef(ref opLogAdded);
                    pOpLog = opLogStmt.DangerousGetHandle();
                }

                BindText(opLogStmt, pOpLog, 1, opId);
                BindText(opLogStmt, pOpLog, 2, nodeId);
                BindInt64(opLogStmt, pOpLog, 3, hlc);
                BindText(opLogStmt, pOpLog, 4, op.Kind);
                BindText(opLogStmt, pOpLog, 5, op.Collection);
                if (op.DocId is { } id) { BindText(opLogStmt, pOpLog, 6, id); }
                else { BindNull(opLogStmt, pOpLog, 6); }
                if (op.PayloadUtf8 is { } utf8) { BindUtf8(opLogStmt, pOpLog, 7, utf8); }
                else { BindText(opLogStmt, pOpLog, 7, op.Payload); }
                BindText(opLogStmt, pOpLog, 8, now);
                BindInt64(opLogStmt, pOpLog, 9, epoch.Hlc);
                BindText(opLogStmt, pOpLog, 10, epoch.OriginNode);
                if (StepDone(db, opLogStmt, pOpLog) is { } opStepErr) { return opStepErr; }

                seq = LastInsertRowid(db, pDb);
                opLogHealthy = pOpLog == 0 || NativeSqlite.Reset(pOpLog) == raw.SQLITE_OK;
            }
            finally
            {
                if (opLogAdded) { opLogLease.Stmt!.DangerousRelease(); }
                opLogLease.Return(opLogHealthy, alreadyReset: opLogHealthy && pOpLog != 0);
            }
        }
        finally
        {
            if (dbAdded) { db.DangerousRelease(); }
        }

        if (entries is not null)
        {
            entries.Add(new OpLogEntry(seq, opId, nodeId, hlc, op.Kind, op.Collection, op.DocId, ResolvePayloadText(in op), now) { Epoch = epoch });
        }

        return 1;
    }

    public static SqliteWriteOutcome AppendLocalBatchRaw(
        sqlite3 db,
        RawHandleState? state,
        string nodeId,
        HybridLogicalClock clock,
        IReadOnlyList<PendingOp> ops,
        CollectionEpoch singleEpoch,
        IReadOnlyList<CollectionEpoch>? epochs,
        string now,
        TimeProvider timeProvider,
        List<OpLogEntry>? entries,
        out long maxSeq,
        out long maxHlc,
        CancellationToken cancellationToken)
    {
        maxSeq = 0;
        maxHlc = 0;
        if (ops.Count == 0) { return 0; }

        if (ops.Count == 1)
        {
            var single = ops[0];
            var ep = epochs is not null ? epochs[0] : singleEpoch;
            return AppendLocalSingleRaw(db, state, nodeId, clock, in single, ep, now, timeProvider, entries, out maxSeq, out maxHlc, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var utcNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var useNative = NativeSqlite.IsAvailable;
        CachedStatementLease docVersionLease = default;
        CachedStatementLease opLogLease = default;
        var docVersionHealthy = false;
        var opLogHealthy = false;
        var dbAdded = false;
        var dvAdded = false;
        var opLogAdded = false;
        nint pDb = 0;
        nint pDv = 0;
        nint pOpLog = 0;

        try
        {
            if (useNative)
            {
                if (state is { DbPtr: > 0 } s)
                {
                    pDb = s.DbPtr;
                }
                else
                {
                    db.DangerousAddRef(ref dbAdded);
                    pDb = db.DangerousGetHandle();
                }
            }

            if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out opLogLease, skipClearBindings: true) is { } opPrepErr)
            {
                return opPrepErr;
            }

            var opLogStmt = opLogLease.Stmt!;
            pOpLog = opLogLease.StmtPtr;
            if (pOpLog == 0 && useNative)
            {
                opLogStmt.DangerousAddRef(ref opLogAdded);
                pOpLog = opLogStmt.DangerousGetHandle();
            }

            BindText(opLogStmt, pOpLog, 2, nodeId);
            BindText(opLogStmt, pOpLog, 8, now);

            string? lastCollection = null;
            string? lastKind = null;
            string? lastDvCollection = null;
            long lastDvDeleted = -1;
            var docVersionResetOk = true;
            var opLogResetOk = true;

            for (var i = 0; i < ops.Count; i++)
            {
                if ((i & 31) == 0 && i > 0) { cancellationToken.ThrowIfCancellationRequested(); }

                var op = ops[i];
                var hlc = op.Hlc > 0 ? op.Hlc : clock.Next();
                var opId = FastUlid.NewString(utcNowMs);

                if (op.DocId is { } docId)
                {
                    if (docVersionLease.Stmt is null)
                    {
                        if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.UpsertDocVersion, UpsertDocVersionPositionalSql, out docVersionLease, skipClearBindings: true) is { } dvPrepErr)
                        {
                            return dvPrepErr;
                        }

                        pDv = docVersionLease.StmtPtr;
                        if (pDv == 0 && useNative)
                        {
                            docVersionLease.Stmt!.DangerousAddRef(ref dvAdded);
                            pDv = docVersionLease.Stmt!.DangerousGetHandle();
                        }

                        BindText(docVersionLease.Stmt!, pDv, 4, nodeId);
                    }

                    var docVersionStmt = docVersionLease.Stmt!;
                    var deleted = string.Equals(op.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal) ? 1L : 0L;
                    if (!ReferenceEquals(lastDvCollection, op.Collection) && !string.Equals(lastDvCollection, op.Collection, StringComparison.Ordinal))
                    {
                        BindText(docVersionStmt, pDv, 1, op.Collection);
                        lastDvCollection = op.Collection;
                    }
                    BindText(docVersionStmt, pDv, 2, docId);
                    BindInt64(docVersionStmt, pDv, 3, hlc);
                    if (lastDvDeleted != deleted)
                    {
                        BindInt64(docVersionStmt, pDv, 5, deleted);
                        lastDvDeleted = deleted;
                    }

                    if (StepDone(db, docVersionStmt, pDv) is { } dvStepErr) { return dvStepErr; }

                    docVersionResetOk &= ResetStmt(docVersionStmt, pDv);
                }

                BindText(opLogStmt, pOpLog, 1, opId);
                BindInt64(opLogStmt, pOpLog, 3, hlc);
                if (!ReferenceEquals(lastKind, op.Kind) && !string.Equals(lastKind, op.Kind, StringComparison.Ordinal))
                {
                    BindText(opLogStmt, pOpLog, 4, op.Kind);
                    lastKind = op.Kind;
                }
                if (!ReferenceEquals(lastCollection, op.Collection) && !string.Equals(lastCollection, op.Collection, StringComparison.Ordinal))
                {
                    BindText(opLogStmt, pOpLog, 5, op.Collection);
                    lastCollection = op.Collection;
                }
                if (op.DocId is { } id) { BindText(opLogStmt, pOpLog, 6, id); }
                else { BindNull(opLogStmt, pOpLog, 6); }
                if (op.PayloadUtf8 is { } utf8) { BindUtf8(opLogStmt, pOpLog, 7, utf8); }
                else { BindText(opLogStmt, pOpLog, 7, op.Payload); }
                var epoch = epochs is not null ? epochs[i] : singleEpoch;
                BindInt64(opLogStmt, pOpLog, 9, epoch.Hlc);
                BindText(opLogStmt, pOpLog, 10, epoch.OriginNode);

                if (StepDone(db, opLogStmt, pOpLog) is { } opStepErr) { return opStepErr; }

                var seq = LastInsertRowid(db, pDb);
                opLogResetOk &= ResetStmt(opLogStmt, pOpLog);

                if (seq > maxSeq) { maxSeq = seq; }
                if (hlc > maxHlc) { maxHlc = hlc; }

                if (entries is not null)
                {
                    entries.Add(new OpLogEntry(seq, opId, nodeId, hlc, op.Kind, op.Collection, op.DocId, ResolvePayloadText(in op), now) { Epoch = epoch });
                }
            }

            docVersionHealthy = docVersionResetOk;
            opLogHealthy = opLogResetOk;
            return ops.Count;
        }
        finally
        {
            if (opLogAdded) { opLogLease.Stmt!.DangerousRelease(); }
            opLogLease.Return(opLogHealthy, alreadyReset: opLogHealthy && pOpLog != 0);
            if (dvAdded) { docVersionLease.Stmt!.DangerousRelease(); }
            docVersionLease.Return(docVersionHealthy, alreadyReset: docVersionHealthy && pDv != 0);
            if (dbAdded) { db.DangerousRelease(); }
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
