using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private TransactionOutcome? ExecuteBulkCreateRun(
        SqliteConnection conn,
        CompiledCollection compiled,
        IReadOnlyList<TransactionOperation> operations,
        int startIndex,
        int count,
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        CancellationToken cancellationToken)
    {
        var preparedBatch = new PreparedDocument[count];
        for (var k = 0; k < count; k++)
        {
            var op = operations[startIndex + k];
            if (op.Data is not { } createData)
            {
                return new EngineValidationFailure($"Operation {startIndex + k} (Create) requires data.");
            }
            if (op.Id is not null && !Identifiers.IsValidDocumentId(op.Id))
            {
                return new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$.");
            }
            if (CheckPayloadText(createData) is { } badText)
            {
                return badText;
            }

            var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, op.Id, createData, isPartialUpdate: false, existingData: null, timeProvider);
            switch (preparedOutcome)
            {
                case DocumentValidationError invalid:
                    return new EngineValidationFailure(invalid.Message);
                case PreparedDocument prepared when CheckTypedText(compiled.Schema, createData, partial: false, prepared) is { } nul:
                    return nul;
                case PreparedDocument prepared:
                    preparedBatch[k] = prepared;
                    break;
            }
        }

        var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
        var now = QueryCompiler.FormatTimestamp(utcNow);
        var db = SqliteRaw.GetHandle(conn);
        var schema = compiled.Schema;
        var needRowids = compiled.HasSearchableFields;
        var storedBatch = new StoredDocument[count];
        long[]? rowids = needRowids ? new long[count] : null;
        var hasFtsRows = false;
        var allMaterialized = true;
        for (var k = 0; k < count; k++)
        {
            if (preparedBatch[k].MaterializedData is null)
            {
                allMaterialized = false;
                break;
            }
        }

        var insertSql = allMaterialized ? compiled.InsertPositionalSql : compiled.InsertReturningPositionalSql;
        if (SqliteRaw.RentStatement(db, insertSql, out var insertLease) is { } prepErr)
        {
            return MapBulkCreateFailure(prepErr);
        }

        var insertHealthy = false;
        try
        {
            var insertStmt = insertLease.Stmt!;
            raw.sqlite3_bind_text(insertStmt, 2, now);
            raw.sqlite3_bind_text(insertStmt, 3, now);

            for (var k = 0; k < count; k++)
            {
                if ((k & 31) == 0 && k > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                ref readonly var p = ref preparedBatch[k];
                raw.sqlite3_bind_text(insertStmt, 1, p.Id);
                BindPreparedColumns(insertStmt, compiled, p, startIndex: 4);

                StoredDocument? stored;
                long rowid;
                if (allMaterialized)
                {
                    if (SqliteRaw.StepDone(db, insertStmt) is { } stepErr)
                    {
                        return MapBulkCreateFailure(stepErr);
                    }

                    stored = new StoredDocument(p.Id, utcNow, utcNow, p.MaterializedData!);
                    rowid = needRowids && p.SearchText.Length > 0 ? raw.sqlite3_last_insert_rowid(db) : 0;
                }
                else
                {
                    if (StepReturningRow(db, insertStmt, compiled, out stored, out rowid) is { } stepErr)
                    {
                        return MapBulkCreateFailure(stepErr);
                    }
                    if (stored is null)
                    {
                        return new StorageFailure("Document insert did not return the stored row.");
                    }
                }

                storedBatch[k] = stored;
                if (needRowids && p.SearchText.Length > 0)
                {
                    rowids![k] = rowid;
                    hasFtsRows = true;
                }

                raw.sqlite3_reset(insertStmt);
            }

            insertHealthy = true;
        }
        finally
        {
            insertLease.Return(insertHealthy);
        }

        if (hasFtsRows)
        {
            if (SqliteRaw.RentStatement(db, compiled.FtsUpsertPositionalSql, out var ftsLease) is { } ftsPrepErr)
            {
                return MapBulkCreateFailure(ftsPrepErr);
            }

            var ftsHealthy = false;
            try
            {
                var ftsStmt = ftsLease.Stmt!;
                for (var k = 0; k < count; k++)
                {
                    ref readonly var p = ref preparedBatch[k];
                    if (p.SearchText.Length == 0)
                    {
                        continue;
                    }

                    raw.sqlite3_bind_int64(ftsStmt, 1, rowids![k]);
                    raw.sqlite3_bind_text(ftsStmt, 2, p.Id);
                    raw.sqlite3_bind_text(ftsStmt, 3, p.SearchText);
                    if (SqliteRaw.StepDone(db, ftsStmt) is { } ftsStepErr)
                    {
                        return MapBulkCreateFailure(ftsStepErr);
                    }

                    raw.sqlite3_reset(ftsStmt);
                }

                ftsHealthy = true;
            }
            finally
            {
                ftsLease.Return(ftsHealthy);
            }
        }

        var collectionName = schema.Name;
        for (var k = 0; k < count; k++)
        {
            var doc = storedBatch[k];
            var writeOp = DocumentWriteOp(OpLogKinds.DocumentInsert, collectionName, doc);
            switch (writeOp)
            {
                case EngineValidationFailure tooLarge:
                    return tooLarge;
                case PendingOp pending:
                    results.Add(new TransactionResultItem(TransactionOpKind.Create, collectionName, doc.Id, AttachPreSerializedData(doc, pending.Payload)));
                    pendingOps.Add(pending with { Hlc = Clock.Next() });
                    break;
            }
        }

        return null;
    }

    private static TransactionOutcome MapBulkCreateFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new StorageFailure("Unexpected write outcome."),
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
