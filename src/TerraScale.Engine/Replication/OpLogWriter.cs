using System.Buffers;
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
    private sealed class CachedUtf8(string text, byte[] utf8)
    {
        public readonly string Text = text;
        public readonly byte[] Utf8 = utf8;
    }

    private static CachedUtf8? _lastNodeIdUtf8;

    private static ReadOnlySpan<byte> DocInsertUtf8 => "doc_insert"u8;
    private static ReadOnlySpan<byte> DocUpdateUtf8 => "doc_update"u8;
    private static ReadOnlySpan<byte> DocUpsertUtf8 => "doc_upsert"u8;
    private static ReadOnlySpan<byte> DocDeleteUtf8 => "doc_delete"u8;
    private static ReadOnlySpan<byte> QueueUtf8 => "queue_change"u8;
    private static ReadOnlySpan<byte> EmptyJsonUtf8 => "{}"u8;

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
        string nodeId, long hlc, string kind, string collection, string? docId, string payload, string createdAt, TimeProvider timeProvider) =>
        new(0, FastUlid.NewString(timeProvider.GetUtcNow()), nodeId, hlc, kind, collection, docId, payload, createdAt);

    public static string ResolvePayloadText(in PendingOp op) =>
        op.Payload.Length > 0 || op.PayloadUtf8 is null ? op.Payload : Encoding.UTF8.GetString(op.PayloadUtf8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static OpLogEntry CreateCommittedEntry(long seq, string opId, string nodeId, long hlc, in PendingOp op, CollectionEpoch epoch, string createdAt)
    {
        if (ReferenceEquals(op.Kind, OpLogKinds.Queue) && op.Payload.Length == 0 && op.PayloadUtf8 is { } rawUtf8)
        {
            return new OpLogEntry(seq, opId, nodeId, hlc, op.Kind, op.Collection, op.DocId, string.Empty, createdAt)
            {
                Epoch = epoch,
                PayloadByteCount = rawUtf8.Length,
            };
        }
        return new OpLogEntry(seq, opId, nodeId, hlc, op.Kind, op.Collection, op.DocId, ResolvePayloadText(in op), createdAt) { Epoch = epoch };
    }

    public static OpLogEntry CreateTransientEntry(
        string nodeId, HybridLogicalClock clock, in PendingOp op, CollectionEpoch epoch, string now, TimeProvider timeProvider)
    {
        var hlc = op.Hlc > 0 ? op.Hlc : clock.Next();
        var opId = FastUlid.NewString(timeProvider.GetUtcNow());
        return CreateCommittedEntry(0, opId, nodeId, hlc, in op, epoch, now);
    }

    public static List<OpLogEntry> CreateTransientEntries(
        string nodeId, HybridLogicalClock clock, IReadOnlyList<PendingOp> ops, CollectionEpoch singleEpoch, IReadOnlyList<CollectionEpoch>? epochs, string now, TimeProvider timeProvider)
    {
        var utcNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var entries = new List<OpLogEntry>(ops.Count);
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var hlc = op.Hlc > 0 ? op.Hlc : clock.Next();
            var opId = FastUlid.NewString(utcNowMs);
            var epoch = epochs is not null ? epochs[i] : singleEpoch;
            entries.Add(CreateCommittedEntry(0, opId, nodeId, hlc, in op, epoch, now));
        }
        return entries;
    }

    public static SqliteWriteOutcome AppendLocalBatch(
        SqliteConnection conn, SqliteTransaction tx, string nodeId, HybridLogicalClock clock, IReadOnlyList<PendingOp> ops,
        IReadOnlyList<CollectionEpoch> epochs, string now, TimeProvider timeProvider, List<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        _ = tx;
        var db = SqliteRaw.GetHandle(conn);
        return AppendLocalBatchRaw(db, SqliteAdapter.GetPooledHandleState(db), nodeId, clock, ops, CollectionEpoch.None, epochs, now, timeProvider, entries, out _, out _, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetNodeIdUtf8(string nodeId)
    {
        var cached = Volatile.Read(ref _lastNodeIdUtf8);
        if (cached is not null && (ReferenceEquals(cached.Text, nodeId) || string.Equals(cached.Text, nodeId, StringComparison.Ordinal))) { return cached.Utf8; }
        var len = Encoding.UTF8.GetByteCount(nodeId);
        var utf8 = GC.AllocateUninitializedArray<byte>(len, pinned: true);
        _ = Encoding.UTF8.GetBytes(nodeId, utf8);
        Volatile.Write(ref _lastNodeIdUtf8, new CachedUtf8(nodeId, utf8));
        return utf8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDeleteKind(string kind) =>
        ReferenceEquals(kind, OpLogKinds.DocumentDelete) || string.Equals(kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetKnownKindUtf8(string kind, out ReadOnlySpan<byte> utf8)
    {
        if (ReferenceEquals(kind, OpLogKinds.DocumentInsert)) { utf8 = DocInsertUtf8; return true; }
        if (ReferenceEquals(kind, OpLogKinds.DocumentUpdate)) { utf8 = DocUpdateUtf8; return true; }
        if (ReferenceEquals(kind, OpLogKinds.DocumentUpsert)) { utf8 = DocUpsertUtf8; return true; }
        if (ReferenceEquals(kind, OpLogKinds.DocumentDelete)) { utf8 = DocDeleteUtf8; return true; }
        if (ReferenceEquals(kind, OpLogKinds.Queue)) { utf8 = QueueUtf8; return true; }
        if (string.Equals(kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)) { utf8 = DocInsertUtf8; return true; }
        if (string.Equals(kind, OpLogKinds.DocumentUpdate, StringComparison.Ordinal)) { utf8 = DocUpdateUtf8; return true; }
        if (string.Equals(kind, OpLogKinds.DocumentUpsert, StringComparison.Ordinal)) { utf8 = DocUpsertUtf8; return true; }
        if (string.Equals(kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)) { utf8 = DocDeleteUtf8; return true; }
        if (string.Equals(kind, OpLogKinds.Queue, StringComparison.Ordinal)) { utf8 = QueueUtf8; return true; }
        utf8 = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDocOp(string kind) => TryGetKnownKindUtf8(kind, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ResolveBatchFirstHlc(HybridLogicalClock clock, IReadOnlyList<PendingOp> ops, long nowMs)
    {
        for (var i = 0; i < ops.Count; i++) { if (ops[i].Hlc <= 0) { return clock.NextBatch(ops.Count, nowMs); } }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindText(sqlite3_stmt stmt, nint pStmt, int idx, string value) { if (pStmt != 0) { _ = NativeSqlite.BindText(pStmt, idx, value); } else { raw.sqlite3_bind_text(stmt, idx, value); } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindInt64(sqlite3_stmt stmt, nint pStmt, int idx, long value) { if (pStmt != 0) { _ = NativeSqlite.BindInt64(pStmt, idx, value); } else { raw.sqlite3_bind_int64(stmt, idx, value); } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindNull(sqlite3_stmt stmt, nint pStmt, int idx) { if (pStmt != 0) { _ = NativeSqlite.BindNull(pStmt, idx); } else { raw.sqlite3_bind_null(stmt, idx); } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindUtf8(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> utf8) { if (pStmt != 0) { _ = NativeSqlite.BindUtf8(pStmt, idx, utf8); } else { SqliteRaw.BindUtf8(stmt, idx, utf8); } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindKindNative(nint pStmt, int idx, string kind) { if (TryGetKnownKindUtf8(kind, out var utf8)) { _ = NativeSqlite.BindUtf8Static(pStmt, idx, utf8); } else { _ = NativeSqlite.BindText(pStmt, idx, kind); } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindKind(sqlite3_stmt stmt, nint pStmt, int idx, string kind) { if (TryGetKnownKindUtf8(kind, out var utf8)) { BindUtf8(stmt, pStmt, idx, utf8); } else { BindText(stmt, pStmt, idx, kind); } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindPayloadNative(nint pStmt, int idx, in PendingOp op)
    {
        if (op.PayloadUtf8 is { } utf8) { _ = NativeSqlite.BindUtf8Static(pStmt, idx, utf8); }
        else if (op.Payload.Length == 2 && op.Payload[0] == '{' && op.Payload[1] == '}') { _ = NativeSqlite.BindUtf8Static(pStmt, idx, EmptyJsonUtf8); }
        else { _ = NativeSqlite.BindText(pStmt, idx, op.Payload); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindPayload(sqlite3_stmt stmt, nint pStmt, int idx, in PendingOp op)
    {
        if (op.PayloadUtf8 is { } utf8) { BindUtf8(stmt, pStmt, idx, utf8); }
        else if (op.Payload.Length == 2 && op.Payload[0] == '{' && op.Payload[1] == '}') { BindUtf8(stmt, pStmt, idx, EmptyJsonUtf8); }
        else { BindText(stmt, pStmt, idx, op.Payload); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindOriginNative(nint pStmt, int idx, string origin, string nodeId, ReadOnlySpan<byte> nodeIdUtf8)
    {
        if (origin.Length == 0) { _ = NativeSqlite.BindUtf8Static(pStmt, idx, ReadOnlySpan<byte>.Empty); }
        else if (ReferenceEquals(origin, nodeId) || string.Equals(origin, nodeId, StringComparison.Ordinal)) { _ = NativeSqlite.BindUtf8Static(pStmt, idx, nodeIdUtf8); }
        else { _ = NativeSqlite.BindText(pStmt, idx, origin); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindOrigin(sqlite3_stmt stmt, nint pStmt, int idx, string origin, string nodeId, ReadOnlySpan<byte> nodeIdUtf8)
    {
        if (origin.Length == 0) { BindUtf8(stmt, pStmt, idx, ReadOnlySpan<byte>.Empty); }
        else if (ReferenceEquals(origin, nodeId) || string.Equals(origin, nodeId, StringComparison.Ordinal)) { BindUtf8(stmt, pStmt, idx, nodeIdUtf8); }
        else { BindText(stmt, pStmt, idx, origin); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SqliteWriteOutcome? StepDone(sqlite3 db, sqlite3_stmt stmt, nint pStmt)
    {
        var rc = pStmt != 0 ? NativeSqlite.Step(pStmt) : raw.sqlite3_step(stmt);
        return rc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, rc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ResetStmt(sqlite3_stmt stmt, nint pStmt) => (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long LastInsertRowid(sqlite3 db, nint pDb) => pDb != 0 ? NativeSqlite.LastInsertRowid(pDb) : raw.sqlite3_last_insert_rowid(db);

    public static SqliteWriteOutcome AppendLocalSingleRaw(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, in PendingOp op, CollectionEpoch epoch,
        string now, TimeProvider timeProvider, List<OpLogEntry>? entries, out long seq, out long hlc, CancellationToken cancellationToken)
    {
        var nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Span<byte> nowBuf = stackalloc byte[64];
        ReadOnlySpan<byte> nowUtf8 = Encoding.UTF8.TryGetBytes(now, nowBuf, out var nowLen) ? (ReadOnlySpan<byte>)nowBuf[..nowLen] : Encoding.UTF8.GetBytes(now);
        return AppendLocalSingleCore(db, state, nodeId, clock, in op, epoch, nowMs, nowUtf8, ReadOnlySpan<byte>.Empty, now, entries, out seq, out hlc, cancellationToken);
    }

    public static SqliteWriteOutcome AppendLocalSingleRaw(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, in PendingOp op, CollectionEpoch epoch,
        long nowMs, ReadOnlySpan<byte> nowUtf8, ReadOnlySpan<byte> collectionUtf8, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc, CancellationToken cancellationToken) =>
        AppendLocalSingleCore(db, state, nodeId, clock, in op, epoch, nowMs, nowUtf8, collectionUtf8, null, entries, out maxSeq, out maxHlc, cancellationToken);

    private static SqliteWriteOutcome AppendLocalSingleCore(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, in PendingOp op, CollectionEpoch epoch,
        long nowMs, ReadOnlySpan<byte> nowUtf8, ReadOnlySpan<byte> collectionUtf8, string? nowText, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc, CancellationToken cancellationToken)
    {
        maxSeq = 0;
        maxHlc = 0;
        cancellationToken.ThrowIfCancellationRequested();
        return state is { IsExclusiveHot: true } && NativeSqlite.IsAvailable
            ? AppendLocalSingleExclusive(db, state, nodeId, clock, in op, epoch, nowMs, nowUtf8, collectionUtf8, nowText, entries, out maxSeq, out maxHlc)
            : AppendLocalSingleGeneral(db, state, nodeId, clock, in op, epoch, nowMs, nowUtf8, collectionUtf8, nowText, entries, out maxSeq, out maxHlc);
    }

    private static unsafe SqliteWriteOutcome AppendLocalSingleExclusive(
        sqlite3 db, RawHandleState state, string nodeId, HybridLogicalClock clock, in PendingOp op, CollectionEpoch epoch,
        long nowMs, ReadOnlySpan<byte> nowUtf8, ReadOnlySpan<byte> collectionUtf8, string? nowText, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc)
    {
        maxSeq = 0;
        maxHlc = op.Hlc > 0 ? op.Hlc : clock.Next(nowMs);
        var nodeIdUtf8 = GetNodeIdUtf8(nodeId);
        var useFastStep = !state.HasProgressHandler;

        Span<byte> docIdBuf = stackalloc byte[128];
        var docIdLen = 0;
        var hasDocIdUtf8 = op.DocId is { } initialDocId
            && initialDocId.Length <= 128
            && Ascii.FromUtf16(initialDocId, docIdBuf, out docIdLen) == OperationStatus.Done;
        Span<byte> opIdBuf = stackalloc byte[26];
        string? opId = null;

        fixed (byte* pNow = nowUtf8)
        fixed (byte* pCol = collectionUtf8)
        fixed (byte* pPayload = op.PayloadUtf8)
        {
            _ = (nint)pNow;
            _ = (nint)pCol;
            _ = (nint)pPayload;

            if (op.DocId is { } docId && IsDocOp(op.Kind))
            {
                var pDv = SqliteRaw.BorrowOpLogPtr(db, state, OpLogStmtSlot.UpsertDocVersion, UpsertDocVersionPositionalSql, out _, out var dvPrepErr);
                if (dvPrepErr is { } dvFail) { return dvFail; }
                if (pDv == 0) { return new SqliteStorageFailure("Failed to pin doc_version statement."); }
                if (!collectionUtf8.IsEmpty) { _ = NativeSqlite.BindUtf8Static(pDv, 1, collectionUtf8); } else { _ = NativeSqlite.BindText(pDv, 1, op.Collection); }
                if (hasDocIdUtf8) { _ = NativeSqlite.BindUtf8Static(pDv, 2, docIdBuf[..docIdLen]); } else { _ = NativeSqlite.BindText(pDv, 2, docId); }
                _ = NativeSqlite.BindInt64(pDv, 3, maxHlc);
                _ = NativeSqlite.BindUtf8Static(pDv, 4, nodeIdUtf8);
                _ = NativeSqlite.BindInt64(pDv, 5, IsDeleteKind(op.Kind) ? 1L : 0L);
                var dvRc = useFastStep ? NativeSqlite.StepFast(pDv) : NativeSqlite.Step(pDv);
                if (dvRc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, dvRc); SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.UpsertDocVersion); return err; }
                if (NativeSqlite.Reset(pDv) != raw.SQLITE_OK) { SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.UpsertDocVersion); }
            }

            var pOpLog = SqliteRaw.BorrowOpLogPtr(db, state, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out _, out var opPrepErr);
            if (opPrepErr is { } opFail) { return opFail; }
            if (pOpLog == 0) { return new SqliteStorageFailure("Failed to pin oplog statement."); }

            if (entries is null) { FastUlid.WriteAscii(nowMs, opIdBuf); _ = NativeSqlite.BindUtf8Static(pOpLog, 1, opIdBuf); }
            else { opId = FastUlid.NewString(nowMs); _ = NativeSqlite.BindText(pOpLog, 1, opId); }

            _ = NativeSqlite.BindUtf8Static(pOpLog, 2, nodeIdUtf8);
            _ = NativeSqlite.BindInt64(pOpLog, 3, maxHlc);
            BindKindNative(pOpLog, 4, op.Kind);
            if (!collectionUtf8.IsEmpty) { _ = NativeSqlite.BindUtf8Static(pOpLog, 5, collectionUtf8); } else { _ = NativeSqlite.BindText(pOpLog, 5, op.Collection); }
            if (op.DocId is { } id) { if (hasDocIdUtf8) { _ = NativeSqlite.BindUtf8Static(pOpLog, 6, docIdBuf[..docIdLen]); } else { _ = NativeSqlite.BindText(pOpLog, 6, id); } } else { _ = NativeSqlite.BindNull(pOpLog, 6); }
            BindPayloadNative(pOpLog, 7, in op);
            _ = NativeSqlite.BindUtf8Static(pOpLog, 8, nowUtf8);
            _ = NativeSqlite.BindInt64(pOpLog, 9, epoch.Hlc);
            BindOriginNative(pOpLog, 10, epoch.OriginNode, nodeId, nodeIdUtf8);

            var opRc = useFastStep ? NativeSqlite.StepFast(pOpLog) : NativeSqlite.Step(pOpLog);
            if (opRc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, opRc); SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.InsertOpLog); return err; }
            maxSeq = LastInsertRowid(db, state.DbPtr);
            if (NativeSqlite.Reset(pOpLog) != raw.SQLITE_OK) { SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.InsertOpLog); }
        }

        if (entries is not null) { entries.Add(CreateCommittedEntry(maxSeq, opId!, nodeId, maxHlc, in op, epoch, nowText ?? Encoding.UTF8.GetString(nowUtf8))); }
        return 1;
    }

    private static SqliteWriteOutcome AppendLocalSingleGeneral(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, in PendingOp op, CollectionEpoch epoch,
        long nowMs, ReadOnlySpan<byte> nowUtf8, ReadOnlySpan<byte> collectionUtf8, string? nowText, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc)
    {
        maxSeq = 0;
        maxHlc = op.Hlc > 0 ? op.Hlc : clock.Next(nowMs);
        var nodeIdUtf8 = GetNodeIdUtf8(nodeId);
        var useNative = NativeSqlite.IsAvailable;
        var dbAdded = false;
        nint pDb = 0;
        string? opId = null;
        try
        {
            if (useNative)
            {
                if (state is { DbPtr: > 0 } s) { pDb = s.DbPtr; }
                else { db.DangerousAddRef(ref dbAdded); pDb = db.DangerousGetHandle(); }
            }

            if (op.DocId is { } docId && IsDocOp(op.Kind))
            {
                if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.UpsertDocVersion, UpsertDocVersionPositionalSql, out var dvLease, skipClearBindings: true) is { } dvPrepErr) { return dvPrepErr; }
                var dvHealthy = false;
                var dvAdded = false;
                var pDv = dvLease.StmtPtr;
                try
                {
                    var dvStmt = dvLease.Stmt!;
                    if (pDv == 0 && useNative) { dvStmt.DangerousAddRef(ref dvAdded); pDv = dvStmt.DangerousGetHandle(); }
                    if (!collectionUtf8.IsEmpty) { BindUtf8(dvStmt, pDv, 1, collectionUtf8); } else { BindText(dvStmt, pDv, 1, op.Collection); }
                    BindText(dvStmt, pDv, 2, docId);
                    BindInt64(dvStmt, pDv, 3, maxHlc);
                    BindUtf8(dvStmt, pDv, 4, nodeIdUtf8);
                    BindInt64(dvStmt, pDv, 5, IsDeleteKind(op.Kind) ? 1L : 0L);
                    if (StepDone(db, dvStmt, pDv) is { } dvStepErr) { return dvStepErr; }
                    dvHealthy = pDv == 0 || NativeSqlite.Reset(pDv) == raw.SQLITE_OK;
                }
                finally { if (dvAdded) { dvLease.Stmt!.DangerousRelease(); } dvLease.Return(dvHealthy, alreadyReset: dvHealthy && pDv != 0); }
            }

            if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out var opLogLease, skipClearBindings: true) is { } opPrepErr) { return opPrepErr; }
            var opLogHealthy = false;
            var opLogAdded = false;
            var pOpLog = opLogLease.StmtPtr;
            try
            {
                var opLogStmt = opLogLease.Stmt!;
                if (pOpLog == 0 && useNative) { opLogStmt.DangerousAddRef(ref opLogAdded); pOpLog = opLogStmt.DangerousGetHandle(); }
                if (entries is null) { Span<byte> opIdBuf = stackalloc byte[26]; FastUlid.WriteAscii(nowMs, opIdBuf); BindUtf8(opLogStmt, pOpLog, 1, opIdBuf); }
                else { opId = FastUlid.NewString(nowMs); BindText(opLogStmt, pOpLog, 1, opId); }
                BindUtf8(opLogStmt, pOpLog, 2, nodeIdUtf8);
                BindInt64(opLogStmt, pOpLog, 3, maxHlc);
                BindKind(opLogStmt, pOpLog, 4, op.Kind);
                if (!collectionUtf8.IsEmpty) { BindUtf8(opLogStmt, pOpLog, 5, collectionUtf8); } else { BindText(opLogStmt, pOpLog, 5, op.Collection); }
                if (op.DocId is { } id) { BindText(opLogStmt, pOpLog, 6, id); } else { BindNull(opLogStmt, pOpLog, 6); }
                BindPayload(opLogStmt, pOpLog, 7, in op);
                BindUtf8(opLogStmt, pOpLog, 8, nowUtf8);
                BindInt64(opLogStmt, pOpLog, 9, epoch.Hlc);
                BindOrigin(opLogStmt, pOpLog, 10, epoch.OriginNode, nodeId, nodeIdUtf8);
                if (StepDone(db, opLogStmt, pOpLog) is { } opStepErr) { return opStepErr; }
                maxSeq = LastInsertRowid(db, pDb);
                opLogHealthy = pOpLog == 0 || NativeSqlite.Reset(pOpLog) == raw.SQLITE_OK;
            }
            finally { if (opLogAdded) { opLogLease.Stmt!.DangerousRelease(); } opLogLease.Return(opLogHealthy, alreadyReset: opLogHealthy && pOpLog != 0); }
        }
        finally { if (dbAdded) { db.DangerousRelease(); } }

        if (entries is not null) { entries.Add(CreateCommittedEntry(maxSeq, opId!, nodeId, maxHlc, in op, epoch, nowText ?? Encoding.UTF8.GetString(nowUtf8))); }
        return 1;
    }

    public static SqliteWriteOutcome AppendLocalBatchRaw(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, IReadOnlyList<PendingOp> ops,
        CollectionEpoch singleEpoch, IReadOnlyList<CollectionEpoch>? epochs, string now, TimeProvider timeProvider,
        List<OpLogEntry>? entries, out long maxSeq, out long maxHlc, CancellationToken cancellationToken)
    {
        var nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Span<byte> nowBuf = stackalloc byte[64];
        ReadOnlySpan<byte> nowUtf8 = Encoding.UTF8.TryGetBytes(now, nowBuf, out var nowLen) ? (ReadOnlySpan<byte>)nowBuf[..nowLen] : Encoding.UTF8.GetBytes(now);
        return AppendLocalBatchCore(db, state, nodeId, clock, ops, singleEpoch, epochs, nowMs, nowUtf8, ReadOnlySpan<byte>.Empty, now, entries, out maxSeq, out maxHlc, cancellationToken);
    }

    public static SqliteWriteOutcome AppendLocalBatchRaw(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, IReadOnlyList<PendingOp> ops,
        CollectionEpoch singleEpoch, IReadOnlyList<CollectionEpoch>? epochs, long nowMs, ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> singleCollectionUtf8, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc, CancellationToken cancellationToken) =>
        AppendLocalBatchCore(db, state, nodeId, clock, ops, singleEpoch, epochs, nowMs, nowUtf8, singleCollectionUtf8, null, entries, out maxSeq, out maxHlc, cancellationToken);

    private static SqliteWriteOutcome AppendLocalBatchCore(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, IReadOnlyList<PendingOp> ops,
        CollectionEpoch singleEpoch, IReadOnlyList<CollectionEpoch>? epochs, long nowMs, ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> singleCollectionUtf8, string? nowText, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc, CancellationToken cancellationToken)
    {
        maxSeq = 0;
        maxHlc = 0;
        if (ops.Count == 0) { return 0; }
        if (ops.Count == 1)
        {
            var single = ops[0];
            var ep = epochs is not null ? epochs[0] : singleEpoch;
            return AppendLocalSingleCore(db, state, nodeId, clock, in single, ep, nowMs, nowUtf8, singleCollectionUtf8, nowText, entries, out maxSeq, out maxHlc, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return state is { IsExclusiveHot: true } && NativeSqlite.IsAvailable
            ? AppendLocalBatchExclusiveTwoLoop(db, state, nodeId, clock, ops, singleEpoch, epochs, nowMs, nowUtf8, singleCollectionUtf8, nowText, entries, out maxSeq, out maxHlc, cancellationToken)
            : AppendLocalBatchGeneral(db, state, nodeId, clock, ops, singleEpoch, epochs, nowMs, nowUtf8, singleCollectionUtf8, nowText, entries, out maxSeq, out maxHlc, cancellationToken);
    }

    private static unsafe SqliteWriteOutcome AppendLocalBatchExclusiveTwoLoop(
        sqlite3 db, RawHandleState state, string nodeId, HybridLogicalClock clock, IReadOnlyList<PendingOp> ops,
        CollectionEpoch singleEpoch, IReadOnlyList<CollectionEpoch>? epochs, long nowMs, ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> singleCollectionUtf8, string? nowText, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc, CancellationToken cancellationToken)
    {
        maxSeq = 0;
        maxHlc = 0;
        var count = ops.Count;
        var firstHlc = ResolveBatchFirstHlc(clock, ops, nowMs);
        var nodeIdUtf8 = GetNodeIdUtf8(nodeId);
        var hasSingleCollection = !singleCollectionUtf8.IsEmpty;
        var useFastStep = !state.HasProgressHandler;
        var opIds = entries is not null ? new string[count] : null;

        Span<byte> docIdBuf = stackalloc byte[128];
        Span<byte> opIdBuf = stackalloc byte[26];

        fixed (byte* pNow = nowUtf8)
        fixed (byte* pCol = singleCollectionUtf8)
        {
            _ = (nint)pNow;
            _ = (nint)pCol;

            nint pDv = 0;
            string? lastDvCollection = null;
            long lastDvDeleted = -1;
            for (var i = 0; i < count; i++)
            {
                if ((i & 31) == 0 && i > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                var op = ops[i];
                if (op.DocId is not { } docId || !IsDocOp(op.Kind)) { continue; }
                if (pDv == 0)
                {
                    pDv = SqliteRaw.BorrowOpLogPtr(db, state, OpLogStmtSlot.UpsertDocVersion, UpsertDocVersionPositionalSql, out _, out var dvPrepErr);
                    if (dvPrepErr is { } dvFail) { return dvFail; }
                    if (pDv == 0) { return new SqliteStorageFailure("Failed to pin doc_version statement."); }
                    _ = NativeSqlite.BindUtf8Static(pDv, 4, nodeIdUtf8);
                    if (hasSingleCollection) { _ = NativeSqlite.BindUtf8Static(pDv, 1, singleCollectionUtf8); }
                }
                if (!hasSingleCollection && !ReferenceEquals(lastDvCollection, op.Collection) && !string.Equals(lastDvCollection, op.Collection, StringComparison.Ordinal))
                {
                    _ = NativeSqlite.BindText(pDv, 1, op.Collection);
                    lastDvCollection = op.Collection;
                }
                if (docId.Length <= 128 && Ascii.FromUtf16(docId, docIdBuf, out var docIdLen) == OperationStatus.Done) { _ = NativeSqlite.BindUtf8Static(pDv, 2, docIdBuf[..docIdLen]); } else { _ = NativeSqlite.BindText(pDv, 2, docId); }
                _ = NativeSqlite.BindInt64(pDv, 3, op.Hlc > 0 ? op.Hlc : firstHlc + i);
                var deleted = IsDeleteKind(op.Kind) ? 1L : 0L;
                if (lastDvDeleted != deleted) { _ = NativeSqlite.BindInt64(pDv, 5, deleted); lastDvDeleted = deleted; }
                var dvRc = useFastStep ? NativeSqlite.StepFast(pDv) : NativeSqlite.Step(pDv);
                if (dvRc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, dvRc); SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.UpsertDocVersion); return err; }
                if (NativeSqlite.Reset(pDv) != raw.SQLITE_OK) { SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.UpsertDocVersion); pDv = 0; lastDvCollection = null; lastDvDeleted = -1; }
            }

            var pOpLog = SqliteRaw.BorrowOpLogPtr(db, state, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out _, out var opPrepErr);
            if (opPrepErr is { } opFail) { return opFail; }
            if (pOpLog == 0) { return new SqliteStorageFailure("Failed to pin oplog statement."); }
            BindHoistedOpLogNative(pOpLog, nodeId, nodeIdUtf8, nowUtf8, singleCollectionUtf8, hasSingleCollection, singleEpoch, epochs is null);

            string? lastKind = null, lastCollection = null;
            for (var i = 0; i < count; i++)
            {
                if ((i & 31) == 0 && i > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                var op = ops[i];
                var hlc = op.Hlc > 0 ? op.Hlc : firstHlc + i;
                FastUlid.WriteAscii(nowMs, opIdBuf);
                _ = NativeSqlite.BindUtf8Static(pOpLog, 1, opIdBuf);
                if (opIds is not null) { opIds[i] = Encoding.ASCII.GetString(opIdBuf); }
                _ = NativeSqlite.BindInt64(pOpLog, 3, hlc);
                if (!ReferenceEquals(lastKind, op.Kind) && !string.Equals(lastKind, op.Kind, StringComparison.Ordinal)) { BindKindNative(pOpLog, 4, op.Kind); lastKind = op.Kind; }
                if (!hasSingleCollection && !ReferenceEquals(lastCollection, op.Collection) && !string.Equals(lastCollection, op.Collection, StringComparison.Ordinal)) { _ = NativeSqlite.BindText(pOpLog, 5, op.Collection); lastCollection = op.Collection; }
                if (op.DocId is { } id) { if (id.Length <= 128 && Ascii.FromUtf16(id, docIdBuf, out var idLen) == OperationStatus.Done) { _ = NativeSqlite.BindUtf8Static(pOpLog, 6, docIdBuf[..idLen]); } else { _ = NativeSqlite.BindText(pOpLog, 6, id); } } else { _ = NativeSqlite.BindNull(pOpLog, 6); }
                fixed (byte* pPayload = op.PayloadUtf8)
                {
                    _ = (nint)pPayload;
                    BindPayloadNative(pOpLog, 7, in op);
                    if (epochs is not null)
                    {
                        var epoch = epochs[i];
                        _ = NativeSqlite.BindInt64(pOpLog, 9, epoch.Hlc);
                        BindOriginNative(pOpLog, 10, epoch.OriginNode, nodeId, nodeIdUtf8);
                    }
                    var opRc = useFastStep ? NativeSqlite.StepFast(pOpLog) : NativeSqlite.Step(pOpLog);
                    if (opRc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, opRc); SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.InsertOpLog); return err; }
                    if (i == count - 1) { maxSeq = LastInsertRowid(db, state.DbPtr); }
                    if (hlc > maxHlc) { maxHlc = hlc; }
                    if (NativeSqlite.Reset(pOpLog) != raw.SQLITE_OK)
                    {
                        SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.InsertOpLog);
                        if (i + 1 < count)
                        {
                            pOpLog = SqliteRaw.BorrowOpLogPtr(db, state, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out _, out var rePrepErr);
                            if (rePrepErr is { } reFail) { return reFail; }
                            if (pOpLog == 0) { return new SqliteStorageFailure("Failed to pin oplog statement."); }
                            BindHoistedOpLogNative(pOpLog, nodeId, nodeIdUtf8, nowUtf8, singleCollectionUtf8, hasSingleCollection, singleEpoch, epochs is null);
                            lastKind = null; lastCollection = null;
                        }
                    }
                }
            }
        }

        if (entries is not null)
        {
            var resolvedNow = nowText ?? Encoding.UTF8.GetString(nowUtf8);
            var firstSeq = maxSeq - count + 1;
            for (var i = 0; i < count; i++)
            {
                var op = ops[i];
                var hlc = op.Hlc > 0 ? op.Hlc : firstHlc + i;
                var epoch = epochs is not null ? epochs[i] : singleEpoch;
                entries.Add(CreateCommittedEntry(firstSeq + i, opIds![i], nodeId, hlc, in op, epoch, resolvedNow));
            }
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindHoistedOpLogNative(
        nint pOpLog, string nodeId, ReadOnlySpan<byte> nodeIdUtf8, ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> singleCollectionUtf8, bool hasSingleCollection, CollectionEpoch singleEpoch, bool hoistEpoch)
    {
        _ = NativeSqlite.BindUtf8Static(pOpLog, 2, nodeIdUtf8);
        _ = NativeSqlite.BindUtf8Static(pOpLog, 8, nowUtf8);
        if (hasSingleCollection) { _ = NativeSqlite.BindUtf8Static(pOpLog, 5, singleCollectionUtf8); }
        if (hoistEpoch) { _ = NativeSqlite.BindInt64(pOpLog, 9, singleEpoch.Hlc); BindOriginNative(pOpLog, 10, singleEpoch.OriginNode, nodeId, nodeIdUtf8); }
    }

    private static SqliteWriteOutcome AppendLocalBatchGeneral(
        sqlite3 db, RawHandleState? state, string nodeId, HybridLogicalClock clock, IReadOnlyList<PendingOp> ops,
        CollectionEpoch singleEpoch, IReadOnlyList<CollectionEpoch>? epochs, long nowMs, ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> singleCollectionUtf8, string? nowText, List<OpLogEntry>? entries, out long maxSeq, out long maxHlc, CancellationToken cancellationToken)
    {
        maxSeq = 0;
        maxHlc = 0;
        var count = ops.Count;
        var firstHlc = ResolveBatchFirstHlc(clock, ops, nowMs);
        var nodeIdUtf8 = GetNodeIdUtf8(nodeId);
        var hasSingleCollection = !singleCollectionUtf8.IsEmpty;
        var resolvedNow = entries is not null ? (nowText ?? Encoding.UTF8.GetString(nowUtf8)) : null;
        var useNative = NativeSqlite.IsAvailable;
        CachedStatementLease docVersionLease = default, opLogLease = default;
        var docVersionHealthy = false;
        var opLogHealthy = false;
        var dbAdded = false;
        var dvAdded = false;
        var opLogAdded = false;
        nint pDb = 0, pDv = 0, pOpLog = 0;

        try
        {
            if (useNative)
            {
                if (state is { DbPtr: > 0 } s) { pDb = s.DbPtr; }
                else { db.DangerousAddRef(ref dbAdded); pDb = db.DangerousGetHandle(); }
            }
            if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.InsertOpLog, InsertOpLogPositionalSql, out opLogLease, skipClearBindings: true) is { } opPrepErr) { return opPrepErr; }
            var opLogStmt = opLogLease.Stmt!;
            pOpLog = opLogLease.StmtPtr;
            if (pOpLog == 0 && useNative) { opLogStmt.DangerousAddRef(ref opLogAdded); pOpLog = opLogStmt.DangerousGetHandle(); }

            BindUtf8(opLogStmt, pOpLog, 2, nodeIdUtf8);
            BindUtf8(opLogStmt, pOpLog, 8, nowUtf8);
            if (hasSingleCollection) { BindUtf8(opLogStmt, pOpLog, 5, singleCollectionUtf8); }
            if (epochs is null) { BindInt64(opLogStmt, pOpLog, 9, singleEpoch.Hlc); BindOrigin(opLogStmt, pOpLog, 10, singleEpoch.OriginNode, nodeId, nodeIdUtf8); }

            Span<byte> opIdBuf = stackalloc byte[26];
            string? lastCollection = null, lastKind = null, lastDvCollection = null;
            long lastDvDeleted = -1;
            var docVersionResetOk = true;
            var opLogResetOk = true;

            for (var i = 0; i < count; i++)
            {
                if ((i & 31) == 0 && i > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                var op = ops[i];
                var hlc = op.Hlc > 0 ? op.Hlc : firstHlc + i;

                if (op.DocId is { } docId && IsDocOp(op.Kind))
                {
                    if (docVersionLease.Stmt is null)
                    {
                        if (SqliteRaw.RentOpLogStatement(db, state, OpLogStmtSlot.UpsertDocVersion, UpsertDocVersionPositionalSql, out docVersionLease, skipClearBindings: true) is { } dvPrepErr) { return dvPrepErr; }
                        pDv = docVersionLease.StmtPtr;
                        if (pDv == 0 && useNative) { docVersionLease.Stmt!.DangerousAddRef(ref dvAdded); pDv = docVersionLease.Stmt!.DangerousGetHandle(); }
                        BindUtf8(docVersionLease.Stmt!, pDv, 4, nodeIdUtf8);
                        if (hasSingleCollection) { BindUtf8(docVersionLease.Stmt!, pDv, 1, singleCollectionUtf8); }
                    }
                    var docVersionStmt = docVersionLease.Stmt!;
                    var deleted = IsDeleteKind(op.Kind) ? 1L : 0L;
                    if (!hasSingleCollection && !ReferenceEquals(lastDvCollection, op.Collection) && !string.Equals(lastDvCollection, op.Collection, StringComparison.Ordinal)) { BindText(docVersionStmt, pDv, 1, op.Collection); lastDvCollection = op.Collection; }
                    BindText(docVersionStmt, pDv, 2, docId);
                    BindInt64(docVersionStmt, pDv, 3, hlc);
                    if (lastDvDeleted != deleted) { BindInt64(docVersionStmt, pDv, 5, deleted); lastDvDeleted = deleted; }
                    if (StepDone(db, docVersionStmt, pDv) is { } dvStepErr) { return dvStepErr; }
                    docVersionResetOk &= ResetStmt(docVersionStmt, pDv);
                }

                string? opId = null;
                if (entries is null) { FastUlid.WriteAscii(nowMs, opIdBuf); BindUtf8(opLogStmt, pOpLog, 1, opIdBuf); }
                else { opId = FastUlid.NewString(nowMs); BindText(opLogStmt, pOpLog, 1, opId); }
                BindInt64(opLogStmt, pOpLog, 3, hlc);
                if (!ReferenceEquals(lastKind, op.Kind) && !string.Equals(lastKind, op.Kind, StringComparison.Ordinal)) { BindKind(opLogStmt, pOpLog, 4, op.Kind); lastKind = op.Kind; }
                if (!hasSingleCollection && !ReferenceEquals(lastCollection, op.Collection) && !string.Equals(lastCollection, op.Collection, StringComparison.Ordinal)) { BindText(opLogStmt, pOpLog, 5, op.Collection); lastCollection = op.Collection; }
                if (op.DocId is { } id) { BindText(opLogStmt, pOpLog, 6, id); } else { BindNull(opLogStmt, pOpLog, 6); }
                BindPayload(opLogStmt, pOpLog, 7, in op);
                var epoch = epochs is not null ? epochs[i] : singleEpoch;
                if (epochs is not null) { BindInt64(opLogStmt, pOpLog, 9, epoch.Hlc); BindOrigin(opLogStmt, pOpLog, 10, epoch.OriginNode, nodeId, nodeIdUtf8); }
                if (StepDone(db, opLogStmt, pOpLog) is { } opStepErr) { return opStepErr; }
                long seq = 0;
                if (entries is not null) { seq = LastInsertRowid(db, pDb); if (seq > maxSeq) { maxSeq = seq; } }
                else if (i == count - 1) { maxSeq = LastInsertRowid(db, pDb); }
                opLogResetOk &= ResetStmt(opLogStmt, pOpLog);
                if (hlc > maxHlc) { maxHlc = hlc; }
                if (entries is not null) { entries.Add(CreateCommittedEntry(seq, opId!, nodeId, hlc, in op, epoch, resolvedNow!)); }
            }

            docVersionHealthy = docVersionResetOk;
            opLogHealthy = opLogResetOk;
            return count;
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
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, string now, CancellationToken cancellationToken)
    {
        var inserted = await SqliteAdapter.ScalarAsync(
            conn, tx, InsertOpLogSql,
            [
                ("@opId", entry.OpId), ("@origin", entry.OriginNode), ("@hlc", entry.Hlc),
                ("@kind", entry.Kind), ("@collection", entry.Collection), ("@docId", entry.DocId),
                ("@payload", entry.Payload), ("@createdAt", entry.CreatedAt),
                ("@epochHlc", entry.Epoch?.Hlc), ("@epochOrigin", entry.Epoch?.OriginNode),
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
        SqliteConnection conn, SqliteTransaction tx, string collection, string docId, long hlc, string originNode, bool deleted, CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn, tx, UpsertDocVersionSql,
            [("@collection", collection), ("@docId", docId), ("@hlc", hlc), ("@origin", originNode), ("@deleted", deleted ? 1L : 0L)],
            cancellationToken);

    public static ValueTask<SqliteWriteOutcome> ClearDocVersionsAsync(
        SqliteConnection conn, SqliteTransaction tx, string collection, CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(conn, tx, "DELETE FROM _ts_doc_versions WHERE collection = @collection;", [("@collection", collection)], cancellationToken);

    public static ValueTask<SqliteWriteOutcome> RecordOriginHlcAsync(
        SqliteConnection conn, SqliteTransaction tx, string originNode, long hlc, string now, CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn, tx,
            UpsertWatermarkSql + " INSERT OR IGNORE INTO _ts_superseded_bookmarks (origin_node, hlc) VALUES (@origin, @hlc);",
            [("@origin", originNode), ("@seq", 0L), ("@hlc", hlc), ("@now", now)],
            cancellationToken);

    public static ValueTask<SqliteWriteOutcome> UpsertPeerCursorAsync(
        SqliteConnection conn, string peerNode, long lastSeq, string now, CancellationToken cancellationToken) =>
        UpsertPeerCursorAsync(conn, transaction: null, peerNode, lastSeq, now, cancellationToken);

    public static ValueTask<SqliteWriteOutcome> UpsertPeerCursorAsync(
        SqliteConnection conn, SqliteTransaction? transaction, string peerNode, long lastSeq, string now, CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn, transaction,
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
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry recorded, string now, CancellationToken cancellationToken)
    {
        if (!string.Equals(recorded.Kind, OpLogKinds.CollectionDrop, StringComparison.Ordinal))
        {
            return await UpdateWatermarkAsync(conn, tx, recorded, now, cancellationToken).ConfigureAwait(false);
        }

        var woken = await SqliteAdapter.ExecuteAsync(
            conn, tx,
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
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry recorded, string now, CancellationToken cancellationToken)
    {
        var updated = await SqliteAdapter.ExecuteAsync(
            conn, tx, UpsertWatermarkSql,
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
