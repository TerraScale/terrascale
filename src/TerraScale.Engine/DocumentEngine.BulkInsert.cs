using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private bool TryExecuteTransactionFast(
        string databaseKey,
        TransactionRequest request,
        CancellationToken cancellationToken,
        out TransactionOutcome outcome)
    {
        if (_gates.TryAcquireFast(databaseKey, out var fastGate))
        {
            using (fastGate)
            {
                if (TryRentFastRawHandle(databaseKey, out var hot))
                {
                    using (hot)
                    {
                        if (hot.Slot.Catalog is { } fastCatalog
                            && TryExecuteTransactionFastRaw(hot.Handle, hot.State, hot.Slot, databaseKey, request, fastCatalog, cancellationToken, out outcome))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        outcome = default;
        return false;
    }

    private bool TryExecuteTransactionFastRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        TransactionRequest request,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken,
        out TransactionOutcome outcome)
    {
        var operations = request.Operations;
        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        string? firstCollection = null;
        var singleCollection = true;
        var singleEpoch = CollectionEpoch.None;
        CollectionEpoch[]? epochs = null;

        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            if (op is null || op.Collection is null || !catalog.TryGetCollection(op.Collection, out var col))
            {
                outcome = default;
                return false;
            }

            if (op.Op == TransactionOpKind.Update)
            {
                if (op.Id is not { } uid
                    || op.Data is not { } udata
                    || !Identifiers.IsValidDocumentId(uid)
                    || col.Schema.Mode == CollectionMode.Schemaless
                    || (col.HasUniqueGroups && slot.DisplacedUniquesState != 1)
                    || CheckPayloadText(udata) is not null
                    || !TryCompileFastDirectPatch(col, udata, out _))
                {
                    outcome = default;
                    return false;
                }
            }
            else if (op.Op != TransactionOpKind.Create)
            {
                outcome = default;
                return false;
            }

            if (firstCollection is null)
            {
                firstCollection = op.Collection;
                if (TryGetCachedLocalEpoch(slot, databaseKey, firstCollection, out var ep))
                {
                    singleEpoch = ep;
                }
                else if (opLogEnabled)
                {
                    outcome = default;
                    return false;
                }
            }
            else if (singleCollection && !string.Equals(firstCollection, op.Collection, StringComparison.Ordinal))
            {
                singleCollection = false;
                if (opLogEnabled)
                {
                    epochs = new CollectionEpoch[operations.Count];
                    Array.Fill(epochs, singleEpoch, 0, i);
                }
            }

            if (!singleCollection && opLogEnabled && !TryGetCachedLocalEpoch(slot, databaseKey, op.Collection, out epochs![i]))
            {
                outcome = default;
                return false;
            }
        }

        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused))
        {
            outcome = refused;
            return true;
        }

        var results = new List<TransactionResultItem>(operations.Count);
        var pendingOps = new List<PendingOp>(operations.Count);
        var utcNow = timeProvider.GetUtcNow();
        var now = QueryCompiler.FormatTimestamp(utcNow);
        var committed = false;

        try
        {
            for (var i = 0; i < operations.Count; i++)
            {
                var op = operations[i];
                catalog.TryGetCollection(op.Collection!, out var compiled);

                if (op.Op == TransactionOpKind.Create)
                {
                    var runEnd = i + 1;
                    while (runEnd < operations.Count
                        && operations[runEnd] is { Op: TransactionOpKind.Create } nextOp
                        && string.Equals(nextOp.Collection, op.Collection, StringComparison.Ordinal))
                    {
                        runEnd++;
                    }

                    var runCount = runEnd - i;
                    if (runCount >= 2)
                    {
                        var batchFailure = ExecuteBulkCreateRunRaw(db, state, compiled!, operations, i, runCount, results, pendingOps, utcNow, now, cancellationToken);
                        if (batchFailure is { } failedBatch)
                        {
                            outcome = failedBatch;
                            return true;
                        }

                        i = runEnd - 1;
                        continue;
                    }

                    if (op.Data is not { } createData) { outcome = new EngineValidationFailure($"Operation {i} (Create) requires data."); return true; }
                    if (op.Id is not null && !Identifiers.IsValidDocumentId(op.Id)) { outcome = new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$."); return true; }
                    if (CheckPayloadText(createData) is { } badText) { outcome = badText; return true; }

                    var preparedOutcome = DocumentCodec.PrepareForWrite(compiled!, op.Id, createData, isPartialUpdate: false, existingData: null, timeProvider);
                    if (preparedOutcome is DocumentValidationError invalid) { outcome = new EngineValidationFailure(invalid.Message); return true; }
                    var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
                    if (CheckTypedText(compiled!.Schema, createData, partial: false, prepared) is { } nul) { outcome = nul; return true; }

                    var insertOutcome = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, now, cancellationToken);
                    var stepErr = RecordWriteWithTimestamps(results, pendingOps, OpLogKinds.DocumentInsert, op, insertOutcome, now, now, Clock.Next());
                    if (stepErr is { } failedStep) { outcome = failedStep; return true; }
                }
                else
                {
                    TryCompileFastDirectPatch(compiled!, op.Data!.Value, out var fastPatch);
                    var updateOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled!, op.Id!, ref fastPatch, now, out var createdAtText, cancellationToken);
                    var stepErr = RecordWriteWithTimestamps(results, pendingOps, OpLogKinds.DocumentUpdate, op, updateOutcome, createdAtText, now, Clock.Next());
                    if (stepErr is { } failedStep) { outcome = failedStep; return true; }
                }
            }

            var commitOutcome = CommitBatchWriteRaw(db, state, slot, databaseKey, pendingOps, singleEpoch, epochs, now, cancellationToken);
            if (commitOutcome is int)
            {
                committed = true;
                outcome = new TransactionResponse(results);
                return true;
            }

            outcome = MapBulkCreateFailure(commitOutcome);
            return true;
        }
        finally
        {
            if (!committed)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
            }
        }
    }

    private TransactionOutcome? RecordWriteWithTimestamps(
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        string opKind,
        TransactionOperation op,
        WriteDocumentOutcome outcome,
        string createdAt,
        string updatedAt,
        long writeHlc) => outcome switch
        {
            StoredDocument doc => DocumentWriteOp(opKind, op.Collection, doc, createdAt, updatedAt) switch
            {
                PendingOp pending => AppendTxItem(results, pendingOps, pending with { Hlc = writeHlc }, op.Op, op.Collection, doc.Id, doc),
                EngineValidationFailure tooLarge => tooLarge,
            },
            CollectionNotFound nf => nf,
            DocumentNotFound dnf => dnf,
            EngineValidationFailure v => v,
            UniqueConstraintFailure u => u,
            ForeignKeyFailure fk => fk,
            StorageFailure s => s,
        };

    private TransactionOutcome? ExecuteBulkCreateRun(
        sqlite3 db,
        RawHandleState? state,
        CompiledCollection compiled,
        IReadOnlyList<TransactionOperation> operations,
        int startIndex,
        int count,
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        CancellationToken cancellationToken)
    {
        var utcNow = timeProvider.GetUtcNow();
        var now = QueryCompiler.FormatTimestamp(utcNow);
        return ExecuteBulkCreateRunRaw(db, state, compiled, operations, startIndex, count, results, pendingOps, utcNow, now, cancellationToken);
    }

    private TransactionOutcome? ExecuteBulkCreateRunRaw(
        sqlite3 db,
        RawHandleState? state,
        CompiledCollection compiled,
        IReadOnlyList<TransactionOperation> operations,
        int startIndex,
        int count,
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        DateTimeOffset utcNow,
        string now,
        CancellationToken cancellationToken)
    {
        var preparedBatch = new PreparedDocument[count];
        for (var k = 0; k < count; k++)
        {
            var op = operations[startIndex + k];
            if (op.Data is not { } createData) { return new EngineValidationFailure($"Operation {startIndex + k} (Create) requires data."); }
            if (op.Id is not null && !Identifiers.IsValidDocumentId(op.Id)) { return new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$."); }
            if (CheckPayloadText(createData) is { } badText) { return badText; }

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

        var schema = compiled.Schema;
        var needRowids = compiled.HasSearchableFields;
        long[]? rowids = needRowids ? new long[count] : null;
        var hasFtsRows = false;

        if (SqliteRaw.RentStatement(db, state, compiled.InsertPositionalSql, out var insertLease, skipClearBindings: true) is { } prepErr) { return MapBulkCreateFailure(prepErr); }

        var insertHealthy = false;
        try
        {
            var insertStmt = insertLease.Stmt!;
            if (NativeSqlite.IsAvailable)
            {
                var stmtAdded = false;
                var dbAdded = false;
                try
                {
                    insertStmt.DangerousAddRef(ref stmtAdded);
                    var pInsert = insertStmt.DangerousGetHandle();
                    nint pDb = 0;
                    if (needRowids)
                    {
                        if (state is { DbPtr: > 0 } s) { pDb = s.DbPtr; }
                        else { db.DangerousAddRef(ref dbAdded); pDb = db.DangerousGetHandle(); }
                    }
                    NativeSqlite.BindText(pInsert, 2, now);
                    NativeSqlite.BindText(pInsert, 3, now);

                    for (var k = 0; k < count; k++)
                    {
                        if ((k & 31) == 0 && k > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                        ref readonly var p = ref preparedBatch[k];
                        NativeSqlite.BindText(pInsert, 1, p.Id);
                        BindPreparedColumnsNative(pInsert, compiled, p, startIndex: 4);
                        var rc = NativeSqlite.Step(pInsert);
                        if (rc != raw.SQLITE_DONE) { return MapBulkCreateFailure(SqliteRaw.MapError(db, rc)); }
                        if (needRowids && p.SearchText.Length > 0)
                        {
                            rowids![k] = NativeSqlite.LastInsertRowid(pDb);
                            hasFtsRows = true;
                        }
                        NativeSqlite.Reset(pInsert);
                    }
                }
                finally
                {
                    if (dbAdded) { db.DangerousRelease(); }
                    if (stmtAdded) { insertStmt.DangerousRelease(); }
                }
            }
            else
            {
                raw.sqlite3_bind_text(insertStmt, 2, now);
                raw.sqlite3_bind_text(insertStmt, 3, now);
                for (var k = 0; k < count; k++)
                {
                    if ((k & 31) == 0 && k > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                    ref readonly var p = ref preparedBatch[k];
                    raw.sqlite3_bind_text(insertStmt, 1, p.Id);
                    BindPreparedColumns(insertStmt, compiled, p, startIndex: 4);
                    if (SqliteRaw.StepDone(db, insertStmt) is { } stepErr) { return MapBulkCreateFailure(stepErr); }
                    if (needRowids && p.SearchText.Length > 0)
                    {
                        rowids![k] = raw.sqlite3_last_insert_rowid(db);
                        hasFtsRows = true;
                    }
                    raw.sqlite3_reset(insertStmt);
                }
            }

            insertHealthy = true;
        }
        finally { insertLease.Return(insertHealthy, alreadyReset: insertHealthy && NativeSqlite.IsAvailable); }

        if (hasFtsRows)
        {
            if (SqliteRaw.RentStatement(db, state, compiled.FtsUpsertPositionalSql, out var ftsLease, skipClearBindings: true) is { } ftsPrepErr) { return MapBulkCreateFailure(ftsPrepErr); }

            var ftsHealthy = false;
            try
            {
                var ftsStmt = ftsLease.Stmt!;
                if (NativeSqlite.IsAvailable)
                {
                    var ftsAdded = false;
                    try
                    {
                        ftsStmt.DangerousAddRef(ref ftsAdded);
                        var pFts = ftsStmt.DangerousGetHandle();
                        for (var k = 0; k < count; k++)
                        {
                            ref readonly var p = ref preparedBatch[k];
                            if (p.SearchText.Length == 0) { continue; }
                            NativeSqlite.BindInt64(pFts, 1, rowids![k]);
                            NativeSqlite.BindText(pFts, 2, p.Id);
                            NativeSqlite.BindText(pFts, 3, p.SearchText);
                            var rc = NativeSqlite.Step(pFts);
                            if (rc != raw.SQLITE_DONE) { return MapBulkCreateFailure(SqliteRaw.MapError(db, rc)); }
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
                        if (p.SearchText.Length == 0) { continue; }
                        raw.sqlite3_bind_int64(ftsStmt, 1, rowids![k]);
                        raw.sqlite3_bind_text(ftsStmt, 2, p.Id);
                        raw.sqlite3_bind_text(ftsStmt, 3, p.SearchText);
                        if (SqliteRaw.StepDone(db, ftsStmt) is { } ftsStepErr) { return MapBulkCreateFailure(ftsStepErr); }
                        raw.sqlite3_reset(ftsStmt);
                    }
                }

                ftsHealthy = true;
            }
            finally { ftsLease.Return(ftsHealthy, alreadyReset: ftsHealthy && NativeSqlite.IsAvailable); }
        }

        var collectionName = schema.Name;
        var ts = new DateTimeOffset(utcNow.UtcDateTime, TimeSpan.Zero);
        for (var k = 0; k < count; k++)
        {
            ref readonly var p = ref preparedBatch[k];
            var rawData = DocumentCodec.BuildRawJsonForPrepared(compiled, p);
            var doc = new StoredDocument(p.Id, ts, ts, rawData);
            var writeOp = DocumentWriteOp(OpLogKinds.DocumentInsert, collectionName, doc, now, now);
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

    private static SqliteWriteOutcome? ApplyBulkFtsChanges(sqlite3 db, CompiledCollection compiled, List<BulkFtsChange> changes)
    {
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
                    if (deleteLease.Stmt is null && SqliteRaw.RentStatement(db, compiled.FtsDeletePositionalSql, out deleteLease) is { } dpErr)
                    {
                        return dpErr;
                    }
                    var deleteStmt = deleteLease.Stmt!;
                    raw.sqlite3_bind_int64(deleteStmt, 1, change.Rowid);
                    if (SqliteRaw.StepDone(db, deleteStmt) is { } dsErr)
                    {
                        return dsErr;
                    }
                    raw.sqlite3_reset(deleteStmt);
                }
                else
                {
                    if (upsertLease.Stmt is null && SqliteRaw.RentStatement(db, compiled.FtsUpsertPositionalSql, out upsertLease) is { } upErr)
                    {
                        return upErr;
                    }
                    var upsertStmt = upsertLease.Stmt!;
                    raw.sqlite3_bind_int64(upsertStmt, 1, change.Rowid);
                    raw.sqlite3_bind_text(upsertStmt, 2, change.Id);
                    raw.sqlite3_bind_text(upsertStmt, 3, change.NewSearchText);
                    if (SqliteRaw.StepDone(db, upsertStmt) is { } usErr)
                    {
                        return usErr;
                    }
                    raw.sqlite3_reset(upsertStmt);
                }
            }

            upsertHealthy = true;
            deleteHealthy = true;
            return null;
        }
        finally
        {
            upsertLease.Return(upsertHealthy);
            deleteLease.Return(deleteHealthy);
        }
    }

    private static string ComputeRawSearchText(
        IReadOnlyList<FieldDefinition> fields,
        sqlite3_stmt stmt,
        Dictionary<string, JsonElement>? extras,
        PatchedColumn?[]? patchedByIndex)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (!field.Searchable) { continue; }
            if (patchedByIndex is not null && patchedByIndex[i] is { } patched)
            {
                DocumentCodec.AppendSearchValue(sb, patched.Element, includeScalars: true);
                continue;
            }

            var ordinal = 3 + i;
            if (raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL) { continue; }
            switch (field.Type)
            {
                case FieldType.Text:
                case FieldType.DateTime:
                case FieldType.Ref:
                    DocumentCodec.AppendToken(sb, raw.sqlite3_column_text(stmt, ordinal).utf8_to_string());
                    break;
                case FieldType.Whole:
                    DocumentCodec.AppendToken(sb, raw.sqlite3_column_int64(stmt, ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case FieldType.Real:
                    DocumentCodec.AppendToken(sb, raw.sqlite3_column_double(stmt, ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case FieldType.Bool:
                    DocumentCodec.AppendToken(sb, raw.sqlite3_column_int64(stmt, ordinal) != 0 ? "true" : "false");
                    break;
                case FieldType.Json:
                    var rawUtf8 = raw.sqlite3_column_blob(stmt, ordinal);
                    try { DocumentCodec.AppendSearchValue(sb, EngineJson.ParseStandalone(rawUtf8), includeScalars: true); }
                    catch (JsonException) { DocumentCodec.AppendToken(sb, Encoding.UTF8.GetString(rawUtf8)); }
                    break;
            }
        }

        if (extras is not null)
        {
            foreach (var kvp in extras)
            {
                DocumentCodec.AppendSearchValue(sb, kvp.Value, includeScalars: false);
            }
        }

        return sb.ToString();
    }

    private static EngineValidationFailure? CheckPayloadText(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) { return null; }
        var rawBytes = JsonMarshal.GetRawUtf8Value(payload);
        if (!Utf8.IsValid(rawBytes)) { return new EngineValidationFailure("Document payload is not valid UTF-8."); }
        return HasUnpairedSurrogateEscape(rawBytes)
            ? new EngineValidationFailure("Document payload contains an unpaired UTF-16 surrogate escape.")
            : null;
    }

    private static bool HasUnpairedSurrogateEscape(ReadOnlySpan<byte> json)
    {
        var i = json.IndexOf((byte)'\\');
        while (i >= 0)
        {
            var next = i + 2;
            if (json[i + 1] == (byte)'u')
            {
                var unit = ReadHex4(json.Slice(i + 2, 4));
                next = i + 6;
                if (unit is >= 0xDC00 and <= 0xDFFF) { return true; }
                if (unit is >= 0xD800 and <= 0xDBFF)
                {
                    if (next + 6 > json.Length || json[next] != (byte)'\\' || json[next + 1] != (byte)'u' || ReadHex4(json.Slice(next + 2, 4)) is < 0xDC00 or > 0xDFFF)
                    {
                        return true;
                    }
                    next += 6;
                }
            }

            var rest = json[next..].IndexOf((byte)'\\');
            i = rest < 0 ? -1 : next + rest;
        }
        return false;
    }

    private static int ReadHex4(ReadOnlySpan<byte> digits)
    {
        var value = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[i];
            value = (value << 4) | digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - '0',
                >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
                _ => digit - 'A' + 10,
            };
        }
        return value;
    }
}
