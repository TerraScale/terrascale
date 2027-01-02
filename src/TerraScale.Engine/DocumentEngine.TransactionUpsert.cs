using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static bool MatchesVersionsRaw(sqlite3 db, RawHandleState state, IReadOnlyList<TransactionOperation> operations, TransactionVersions expected)
    {
        if (operations.Count != expected.Versions.Count
            || SqliteRaw.BorrowExclusiveStatement(db, state, RawDocVersionSql, out var stmt, out var pStmt, skipClearBindings: true) is not null)
        {
            return false;
        }

        var healthy = false;
        try
        {
            for (var i = 0; i < operations.Count; i++)
            {
                var op = operations[i];
                if (op.Id is null) { return false; }
                healthy = false;
                if (raw.sqlite3_bind_text(stmt, 1, op.Collection) != raw.SQLITE_OK || raw.sqlite3_bind_text(stmt, 2, op.Id) != raw.SQLITE_OK) { return false; }
                var rc = RawStep(state, stmt, pStmt);
                var version = expected.Versions[i];
                var matches = rc == raw.SQLITE_DONE
                    ? version.Hlc == 0 && version.OriginNode.Length == 0
                    : rc == raw.SQLITE_ROW && raw.sqlite3_column_int64(stmt, 0) == version.Hlc
                        && raw.sqlite3_column_text(stmt, 1).utf8_to_string() == version.OriginNode;
                healthy = RawReset(stmt, pStmt) == raw.SQLITE_OK;
                if (!healthy || !matches) { return false; }
            }

            return true;
        }
        finally
        {
            if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, RawDocVersionSql); }
        }
    }

    private TransactionOutcome? ExecuteTransactionUpsertRaw(
        sqlite3 db, RawHandleState state, string databaseKey, CompiledCollection compiled, TransactionOperation op,
        TransactionResults results, List<PendingOp> pendingOps, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8, ref List<(string Collection, ulong DictId)>? stagedDicts, CancellationToken cancellationToken)
    {
        var payload = op.Data!.Value;
        if (CheckPayloadText(payload) is { } badText) { return badText; }
        var preparation = DocumentCodec.PrepareForWrite(compiled, op.Id, payload, isPartialUpdate: false, existingData: null, timeProvider);
        if (preparation is DocumentValidationError invalid) { return new EngineValidationFailure(invalid.Message); }
        var prepared = preparation is PreparedDocument ready ? ready : default;
        if (!prepared.TextValidated && CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul) { return nul; }
        if (ProbeExistsRaw(db, state, compiled, op.Id!, out var exists) is { } error) { return MapBulkCreateFailure(error); }

        if (!exists)
        {
            var inserted = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, nowUtf8, out var snapshot, out var bytes, cancellationToken, ref stagedDicts, databaseKey: databaseKey, canStageDict: true);
            return RecordWriteFromSnapshot(results, pendingOps, OpLogKinds.DocumentUpsert, op, inserted, snapshot, bytes, nowUtf8, Clock.Next());
        }

        var updated = ExecuteUpsertOverwriteRaw(db, state, compiled, prepared, nowUtf8, cancellationToken, databaseKey);
        if (updated is StoredDocument doc) { ObserveWriteTimestamp(databaseKey, doc.UpdatedAt); }
        return RecordWrite(results, pendingOps, OpLogKinds.DocumentUpsert, op, updated, Clock.Next());
    }
}
