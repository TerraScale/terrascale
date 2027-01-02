using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static AggregateDocumentsOutcome RunAggregateSql(
        sqlite3 db, RawHandleState? state, CompiledWhere compiled,
        List<AggregateColumn> columns, string sql, bool wholeAsText, CancellationToken cancellationToken, AggregatePaging? paging = null, bool expressions = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prepErr = SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: compiled.Parameters.Count == 0);
        if (prepErr is { } err) { return err is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(err)); }

        var healthy = false; var wasReset = false;
        var buffer = EngineJson.AcquireBuffer(); var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            var stmt = lease.Stmt!; var pStmt = lease.StmtPtr; var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                if (compiled.Parameters.Count > 0) { SqliteRaw.BindNamedParameters(stmt, pStmt, compiled.Parameters); }
                var useFastStep = state is { HasProgressHandler: false };
                var rows = new List<IReadOnlyDictionary<string, JsonElement>>(16);
                object?[]? lastKeys = null;
                int rc;
                while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    if (paging is { } page && rows.Count >= page.Limit)
                    {
                        if (pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                        healthy = true;
                        return new AggregateResponse(rows, NextCursor: lastKeys is null ? null : QueryCompiler.EncodeCursor(page.Keys, lastKeys));
                    }
                    if (rows.Count >= QueryLimits.MaxAggregateRows)
                    {
                        if (pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                        healthy = true;
                        return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
                    }
                    var row = ReadAggregateRowRaw(db, columns, stmt, pStmt, buffer, writer, wholeAsText, out var decodeFailed);
                    if (row is null)
                    {
                        return decodeFailed ? new StorageFailure("Failed to decode compact aggregate column payload.") : AggregateOverflow();
                    }
                    rows.Add(row);
                    if (paging is { } current) { lastKeys = ReadKeyValues(stmt, pStmt, current.KeyOrdinals); }
                }
                if (rc == raw.SQLITE_DONE && pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                if (rc != raw.SQLITE_DONE)
                {
                    if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
                    var mapped = SqliteRaw.MapError(db, rc);
                    if (IsAggregateIntegerOverflow(rc, mapped))
                    {
                        return expressions ? new EngineValidationFailure(ExpressionOverflowMessage, new ExpressionOverflow()) : AggregateOverflow();
                    }
                    return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
                }
                healthy = true;
                return new AggregateResponse(rows);
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static RawJsonDocumentData? ReadAggregateRowRaw(
        sqlite3 db, List<AggregateColumn> columns, sqlite3_stmt stmt, nint pStmt, ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer, bool wholeAsText, out bool decodeFailed)
    {
        decodeFailed = false;
        buffer.ResetWrittenCount();
        writer.Reset(buffer);
        writer.WriteStartObject();
        var count = columns.Count;
        for (var i = 0; i < count; i++)
        {
            var col = columns[i];
            writer.WritePropertyName(col.Output);
            var colType = pStmt != 0 ? NativeSqlite.ColumnType(pStmt, i) : raw.sqlite3_column_type(stmt, i);
            if (colType == raw.SQLITE_NULL) { writer.WriteNullValue(); }
            else if (colType == raw.SQLITE_INTEGER)
            {
                var v = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, i) : raw.sqlite3_column_int64(stmt, i);
                if (col.IsBool) { writer.WriteBooleanValue(v != 0); } else if (wholeAsText && col.IsMetric) { writer.WriteStringValue(v.ToString(System.Globalization.CultureInfo.InvariantCulture)); } else { writer.WriteNumberValue(v); }
            }
            else if (colType == raw.SQLITE_FLOAT)
            {
                var value = pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, i) : raw.sqlite3_column_double(stmt, i);
                if (!double.IsFinite(value)) { return null; }
                writer.WriteNumberValue(value);
            }
            else
            {
                var span = pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, i) : raw.sqlite3_column_blob(stmt, i);
                if (colType == raw.SQLITE_BLOB && PayloadCodec.IsEncodedBlob(span))
                {
                    if (!PayloadCodec.TryDecodeToUtf8(span, out var decoded)
                        && !(PayloadCodec.TryReadDictId(span, out var dictId)
                            && ((pStmt != 0 && NativeFunctions.TryLoadDictionaryFromStmt(pStmt, dictId))
                                || PayloadCodec.TryLoadDictionaryRaw(db, dictId))
                            && PayloadCodec.TryDecodeToUtf8(span, out decoded)))
                    {
                        decodeFailed = true;
                        return null;
                    }

                    writer.WriteStringValue(decoded);
                }
                else
                {
                    writer.WriteStringValue(span);
                }
            }
        }
        writer.WriteEndObject();
        writer.Flush();
        return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
    }
}
