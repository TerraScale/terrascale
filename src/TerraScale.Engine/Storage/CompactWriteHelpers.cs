using System.Buffers;
using System.Text;
using SQLitePCL;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly record struct BulkFtsChange(long Rowid, string Id, string NewSearchText);

internal readonly record struct BulkFtsFailure(int Index, SqliteWriteOutcome Error);

internal static class CompactWriteHelpers
{
    private const int MinCompactCheckChars = 24;

    public static void BindCompactJsonStringNative(nint pStmt, int index, string json, bool allowCompact, ulong dictId)
    {
        if (!allowCompact || json.Length < MinCompactCheckChars)
        {
            NativeSqlite.BindText(pStmt, index, json);
            return;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var len = Encoding.UTF8.GetBytes(json, buf);
            var utf8 = buf[..len];
            if (PayloadCodec.TryEncodeJson(utf8, dictId, out var encoded))
            {
                NativeSqlite.BindBlob(pStmt, index, encoded);
            }
            else
            {
                NativeSqlite.BindUtf8(pStmt, index, utf8);
            }
        }
        finally
        {
            if (rented is not null) { ArrayPool<byte>.Shared.Return(rented); }
        }
    }

    public static void BindCompactJsonString(sqlite3_stmt stmt, int index, string json, bool allowCompact, ulong dictId)
    {
        if (!allowCompact || json.Length < MinCompactCheckChars)
        {
            raw.sqlite3_bind_text(stmt, index, json);
            return;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var len = Encoding.UTF8.GetBytes(json, buf);
            var utf8 = buf[..len];
            if (PayloadCodec.TryEncodeJson(utf8, dictId, out var encoded))
            {
                raw.sqlite3_bind_blob(stmt, index, encoded);
            }
            else
            {
                SqliteRaw.BindUtf8(stmt, index, utf8);
            }
        }
        finally
        {
            if (rented is not null) { ArrayPool<byte>.Shared.Return(rented); }
        }
    }

    public static object EncodeCompactJsonValue(string json, bool allowCompact, ulong dictId)
    {
        if (!allowCompact || json.Length < MinCompactCheckChars)
        {
            return json;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var len = Encoding.UTF8.GetBytes(json, buf);
            var utf8 = buf[..len];
            return PayloadCodec.TryEncodeJson(utf8, dictId, out var encoded) ? encoded : json;
        }
        finally
        {
            if (rented is not null) { ArrayPool<byte>.Shared.Return(rented); }
        }
    }

    public static SqliteWriteOutcome? ExecuteFtsDeleteRaw(sqlite3 db, RawHandleState? state, CompiledCollection compiled, long rowid)
    {
        if (SqliteRaw.RentStatement(db, state, compiled.FtsDeletePositionalSql, out var lease) is { } prepErr) { return prepErr; }
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_int64(stmt, 1, rowid);
            var err = SqliteRaw.StepDone(db, stmt);
            healthy = err is null;
            return err;
        }
        finally { lease.Return(healthy); }
    }

    public static unsafe SqliteWriteOutcome? ExecuteContentlessFtsUpsertRawUtf8(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, long rowid, ReadOnlySpan<byte> contentUtf8, bool isFreshInsert)
    {
        if (!isFreshInsert && ExecuteFtsDeleteRaw(db, state, compiled, rowid) is { } delErr) { return delErr; }

        var sql = compiled.FtsInsertPositionalSql;
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
            var healthy = false;
            try
            {
                if (BindAndStepContentlessFtsUtf8(db, stmt, pStmt, useFastStep, rowid, contentUtf8) is { } err) { return err; }
                healthy = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
                return null;
            }
            finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
        }

        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } rentErr) { return rentErr; }
        var rentHealthy = false;
        var wasReset = false;
        var added = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
            if (BindAndStepContentlessFtsUtf8(db, stmt, pStmt, useFastStep, rowid, contentUtf8) is { } err) { return err; }
            if (pStmt != 0) { rentHealthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; wasReset = rentHealthy; }
            else { rentHealthy = true; }
            return null;
        }
        finally
        {
            if (added) { lease.Stmt!.DangerousRelease(); }
            lease.Return(rentHealthy, alreadyReset: wasReset);
        }
    }

    private static unsafe SqliteWriteOutcome? BindAndStepContentlessFtsUtf8(sqlite3 db, sqlite3_stmt stmt, nint pStmt, bool useFastStep, long rowid, ReadOnlySpan<byte> contentUtf8)
    {
        if (pStmt != 0)
        {
            fixed (byte* pContent = contentUtf8)
            {
                _ = pContent;
                NativeSqlite.BindInt64(pStmt, 1, rowid);
                NativeSqlite.BindUtf8Static(pStmt, 2, contentUtf8);
                var rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                return rc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, rc);
            }
        }

        raw.sqlite3_bind_int64(stmt, 1, rowid);
        SqliteRaw.BindUtf8(stmt, 2, contentUtf8);
        return SqliteRaw.StepDone(db, stmt);
    }

    public static SqliteWriteOutcome? ExecuteContentlessFtsUpsertRaw(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, long rowid, string content, bool isFreshInsert)
    {
        if (!isFreshInsert && ExecuteFtsDeleteRaw(db, state, compiled, rowid) is { } delErr) { return delErr; }

        var sql = compiled.FtsInsertPositionalSql;
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return prepErr; }
        var healthy = false;
        var wasReset = false;
        var added = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
            if (pStmt != 0)
            {
                NativeSqlite.BindInt64(pStmt, 1, rowid);
                NativeSqlite.BindText(pStmt, 2, content);
                var rc = state is { HasProgressHandler: false } ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                if (rc != raw.SQLITE_DONE) { return SqliteRaw.MapError(db, rc); }
                healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                wasReset = healthy;
                return null;
            }

            raw.sqlite3_bind_int64(stmt, 1, rowid);
            raw.sqlite3_bind_text(stmt, 2, content);
            var err = SqliteRaw.StepDone(db, stmt);
            healthy = err is null;
            return err;
        }
        finally
        {
            if (added) { lease.Stmt!.DangerousRelease(); }
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    public static unsafe BulkFtsFailure? ExecuteBulkContentlessFtsExclusive(
        sqlite3 db, RawHandleState state, CompiledCollection compiled, PreparedDocument[] preparedBatch, int count, ReadOnlySpan<long> rowids, Func<bool>? isExpired)
    {
        var sql = compiled.FtsInsertPositionalSql;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out _, out var pFts, skipClearBindings: true) is { } ftsPrepErr) { return new BulkFtsFailure(-1, ftsPrepErr); }
        if (pFts == 0) { return ExecuteBulkContentlessFtsRented(db, state, compiled, preparedBatch, count, rowids, isExpired); }

        var useFastStep = !state.HasProgressHandler;
        for (var k = 0; k < count; k++)
        {
            ref readonly var p = ref preparedBatch[k];
            if ((k & 31) == 31 && isExpired is not null && isExpired()) { return new BulkFtsFailure(-2, new SqliteStorageFailure("Expired")); }
            if (p.SearchTextUtf8Length <= 0 && p.SearchText.Length == 0) { continue; }
            NativeSqlite.BindInt64(pFts, 1, rowids[k]);
            int rc;
            if (p.SearchTextUtf8Length > 0)
            {
                var ftsUtf8 = p.SearchTextUtf8.AsSpan(0, p.SearchTextUtf8Length);
                fixed (byte* pFtsData = ftsUtf8) { _ = pFtsData; NativeSqlite.BindUtf8Static(pFts, 2, ftsUtf8); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
            }
            else { NativeSqlite.BindText(pFts, 2, p.SearchText); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
            if (rc != raw.SQLITE_DONE) { var mapped = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, sql); return new BulkFtsFailure(k, mapped); }
            var resetRc = NativeSqlite.Reset(pFts);
            if (resetRc != raw.SQLITE_OK) { var mapped = SqliteRaw.MapError(db, resetRc); SqliteRaw.EvictExclusiveStatement(state, sql); return new BulkFtsFailure(k, mapped); }
        }
        return null;
    }

    public static unsafe BulkFtsFailure? ExecuteBulkContentlessFtsRented(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, PreparedDocument[] preparedBatch, int count, ReadOnlySpan<long> rowids, Func<bool>? isExpired)
    {
        if (SqliteRaw.RentStatement(db, state, compiled.FtsInsertPositionalSql, out var ftsLease, skipClearBindings: true) is { } ftsPrepErr) { return new BulkFtsFailure(-1, ftsPrepErr); }
        var ftsHealthy = false;
        try
        {
            var ftsStmt = ftsLease.Stmt!;
            if (NativeSqlite.IsAvailable)
            {
                var ftsAdded = false;
                try
                {
                    var pFts = ftsLease.StmtPtr;
                    if (pFts == 0) { ftsStmt.DangerousAddRef(ref ftsAdded); pFts = ftsStmt.DangerousGetHandle(); }
                    var useFastStep = state is { HasProgressHandler: false };
                    for (var k = 0; k < count; k++)
                    {
                        ref readonly var p = ref preparedBatch[k];
                        if ((k & 31) == 31 && isExpired is not null && isExpired()) { return new BulkFtsFailure(-2, new SqliteStorageFailure("Expired")); }
                        if (p.SearchTextUtf8Length <= 0 && p.SearchText.Length == 0) { continue; }
                        NativeSqlite.BindInt64(pFts, 1, rowids[k]);
                        int rc;
                        if (p.SearchTextUtf8Length > 0)
                        {
                            var ftsUtf8 = p.SearchTextUtf8.AsSpan(0, p.SearchTextUtf8Length);
                            fixed (byte* pFtsData = ftsUtf8) { _ = pFtsData; NativeSqlite.BindUtf8Static(pFts, 2, ftsUtf8); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
                        }
                        else { NativeSqlite.BindText(pFts, 2, p.SearchText); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
                        if (rc != raw.SQLITE_DONE) { return new BulkFtsFailure(k, SqliteRaw.MapError(db, rc)); }
                        NativeSqlite.Reset(pFts);
                    }
                }
                finally { if (ftsAdded) { ftsStmt.DangerousRelease(); } }
            }
            else
            {
                for (var k = 0; k < count; k++)
                {
                    ref readonly var p = ref preparedBatch[k];
                    if ((k & 31) == 31 && isExpired is not null && isExpired()) { return new BulkFtsFailure(-2, new SqliteStorageFailure("Expired")); }
                    if (p.SearchTextUtf8Length <= 0 && p.SearchText.Length == 0) { continue; }
                    raw.sqlite3_bind_int64(ftsStmt, 1, rowids[k]);
                    if (p.SearchTextUtf8Length > 0) { raw.sqlite3_bind_text(ftsStmt, 2, p.SearchTextUtf8.AsSpan(0, p.SearchTextUtf8Length)); }
                    else { raw.sqlite3_bind_text(ftsStmt, 2, p.SearchText); }
                    if (SqliteRaw.StepDone(db, ftsStmt) is { } ftsStepErr) { return new BulkFtsFailure(k, ftsStepErr); }
                    raw.sqlite3_reset(ftsStmt);
                }
            }
            ftsHealthy = true; return null;
        }
        finally { ftsLease.Return(ftsHealthy, alreadyReset: ftsHealthy && NativeSqlite.IsAvailable); }
    }

    public static SqliteWriteOutcome? ApplyBulkFtsChanges(sqlite3 db, CompiledCollection compiled, List<BulkFtsChange> changes)
    {
        if (compiled.IsContentlessFts) { return ApplyBulkContentlessFtsChanges(db, compiled, changes); }

        CachedStatementLease upsertLease = default;
        CachedStatementLease deleteLease = default;
        var upsertHealthy = false;
        var deleteHealthy = false;
        try
        {
            for (var i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                if (change.NewSearchText.Length == 0)
                {
                    if (deleteLease.Stmt is null && SqliteRaw.RentStatement(db, compiled.FtsDeletePositionalSql, out deleteLease) is { } dpErr) { return dpErr; }
                    var deleteStmt = deleteLease.Stmt!;
                    raw.sqlite3_bind_int64(deleteStmt, 1, change.Rowid);
                    if (SqliteRaw.StepDone(db, deleteStmt) is { } dsErr) { return dsErr; }
                    raw.sqlite3_reset(deleteStmt);
                }
                else
                {
                    if (upsertLease.Stmt is null && SqliteRaw.RentStatement(db, compiled.FtsUpsertPositionalSql, out upsertLease) is { } upErr) { return upErr; }
                    var upsertStmt = upsertLease.Stmt!;
                    raw.sqlite3_bind_int64(upsertStmt, 1, change.Rowid);
                    raw.sqlite3_bind_text(upsertStmt, 2, change.Id);
                    raw.sqlite3_bind_text(upsertStmt, 3, change.NewSearchText);
                    if (SqliteRaw.StepDone(db, upsertStmt) is { } usErr) { return usErr; }
                    raw.sqlite3_reset(upsertStmt);
                }
            }
            upsertHealthy = true; deleteHealthy = true; return null;
        }
        finally { upsertLease.Return(upsertHealthy); deleteLease.Return(deleteHealthy); }
    }

    private static SqliteWriteOutcome? ApplyBulkContentlessFtsChanges(sqlite3 db, CompiledCollection compiled, List<BulkFtsChange> changes)
    {
        CachedStatementLease insertLease = default;
        CachedStatementLease deleteLease = default;
        var insertHealthy = false;
        var deleteHealthy = false;
        try
        {
            for (var i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                if (deleteLease.Stmt is null && SqliteRaw.RentStatement(db, compiled.FtsDeletePositionalSql, out deleteLease) is { } dpErr) { return dpErr; }
                var deleteStmt = deleteLease.Stmt!;
                raw.sqlite3_bind_int64(deleteStmt, 1, change.Rowid);
                if (SqliteRaw.StepDone(db, deleteStmt) is { } dsErr) { return dsErr; }
                raw.sqlite3_reset(deleteStmt);
                if (change.NewSearchText.Length == 0) { continue; }
                if (insertLease.Stmt is null && SqliteRaw.RentStatement(db, compiled.FtsInsertPositionalSql, out insertLease) is { } ipErr) { return ipErr; }
                var insertStmt = insertLease.Stmt!;
                raw.sqlite3_bind_int64(insertStmt, 1, change.Rowid);
                raw.sqlite3_bind_text(insertStmt, 2, change.NewSearchText);
                if (SqliteRaw.StepDone(db, insertStmt) is { } isErr) { return isErr; }
                raw.sqlite3_reset(insertStmt);
            }
            insertHealthy = true; deleteHealthy = true; return null;
        }
        finally { insertLease.Return(insertHealthy); deleteLease.Return(deleteHealthy); }
    }

    public static void AppendSafeFieldJsonExpr(StringBuilder sb, FieldType type, string quotedColumn) =>
        CompiledCollection.AppendFieldJsonExpr(sb, type, quotedColumn);
}
