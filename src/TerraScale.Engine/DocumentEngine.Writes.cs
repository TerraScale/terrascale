using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct DeletedRefs(IReadOnlyDictionary<string, string>? Values);

    private readonly union DeletedRefsOutcome(DeletedRefs, StorageFailure);

    internal static bool TryEncodeValidIdAscii(string id, Span<byte> dest, out int len)
    {
        var chars = id.AsSpan();
        if ((uint)(chars.Length - 1) >= 128u || chars.Length > dest.Length) { len = 0; return false; }
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if ((uint)(ch - 'a') <= ('z' - 'a') || (uint)(ch - 'A') <= ('Z' - 'A') || (uint)(ch - '0') <= ('9' - '0') || ch is '_' or '-') { dest[i] = (byte)ch; }
            else { len = 0; return false; }
        }
        len = chars.Length;
        return true;
    }

    private static EngineValidationFailure? CheckTypedText(CollectionDefinition schema, JsonElement payload, bool partial, PreparedDocument prepared)
    {
        if (prepared.TextValidated || schema.Mode == CollectionMode.Schemaless) { return null; }

        var colValues = prepared.ColumnValues;
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            var value = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(field.Name);
            if (field.Type is FieldType.Text or FieldType.Ref && value is string text && text.Contains('\0') && (!partial || payload.TryGetProperty(field.Name, out _)))
            {
                return new EngineValidationFailure($"Field '{field.Name}' contains a NUL character (U+0000); typed text fields cannot store it.");
            }
        }
        return null;
    }

    private static EngineValidationFailure? CheckPatchedTypedText(CompiledCollection compiled, CompiledBulkPatch patch)
    {
        for (var i = 0; i < patch.TypedColumns.Count; i++)
        {
            var col = patch.TypedColumns[i];
            if (col.SqlValue is string text && text.Contains('\0') && compiled.FieldMap.TryGetValue(col.Name, out var field) && field.Type is FieldType.Text or FieldType.Ref)
            {
                return new EngineValidationFailure($"Field '{field.Name}' contains a NUL character (U+0000); typed text fields cannot store it.");
            }
        }
        return null;
    }

    private ValueTask<WriteDocumentOutcome> InsertInTransactionAsync(
        SqliteConnection conn, SqliteTransaction tx, string databaseKey, CompiledCollection compiled,
        JsonElement payload, string? explicitId, CancellationToken cancellationToken)
    {
        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId))
        {
            return ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage));
        }
        if (CheckPayloadText(payload) is { } badText) { return ValueTask.FromResult<WriteDocumentOutcome>(badText); }

        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure(invalid.Message)),
            PreparedDocument prepared when CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul => ValueTask.FromResult<WriteDocumentOutcome>(nul),
            PreparedDocument prepared => ValueTask.FromResult(ExecuteInsertPrepared(conn, tx, databaseKey, compiled, prepared, cancellationToken)),
        };
    }

    private WriteDocumentOutcome ExecuteInsertPrepared(
        SqliteConnection conn, SqliteTransaction tx, string databaseKey, CompiledCollection compiled, PreparedDocument prepared, CancellationToken cancellationToken)
    {
        _ = tx;
        var db = SqliteRaw.GetHandle(conn);
        var utcNow = NextWriteTimestamp(databaseKey, db);
        Span<byte> nowBuf = stackalloc byte[28];
        var nowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf);
        return ExecuteInsertPreparedRaw(db, SqliteAdapter.GetPooledHandleState(db), compiled, prepared, utcNow, nowBuf[..nowLen], out _, out _, cancellationToken, databaseKey: databaseKey);
    }

    private WriteDocumentOutcome ExecuteInsertPreparedRaw(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, PreparedDocument prepared,
        DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8, out byte[]? snapshotUtf8, out int dataBytes, CancellationToken cancellationToken, ref List<(string Collection, ulong DictId)>? stagedDicts, StoredDocument? forkSource = null, string? databaseKey = null, bool canStageDict = false)
    {
        snapshotUtf8 = null;
        dataBytes = 0;
        cancellationToken.ThrowIfCancellationRequested();

        long rowid = 0;
        var hasFtsUtf8 = prepared.SearchTextUtf8Length > 0;
        var needRowid = compiled.HasFtsTable && compiled.HasSearchableFields && (hasFtsUtf8 || prepared.SearchText.Length > 0);
        var compact = CompactStorageEnabled;
        var dictId = compact ? GetOrTrainSingleDictionaryRaw(db, databaseKey, compiled, in prepared, ref stagedDicts, canStageDict) : 0UL;

        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, compiled.InsertPositionalSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return MapWriteError(prepErr); }
            var healthy = false;
            try
            {
                if (BindAndStepInsert(db, state, stmt, pStmt, compiled, prepared, nowUtf8, needRowid, out rowid, forkSource, compact, dictId) is { } stepErr) { return MapWriteError(stepErr); }
                healthy = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
            }
            finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, compiled.InsertPositionalSql); } }
        }
        else
        {
            if (SqliteRaw.RentStatement(db, state, compiled.InsertPositionalSql, out var lease, skipClearBindings: true) is { } prepErr) { return MapWriteError(prepErr); }
            var healthy = false;
            var wasReset = false;
            var stmtAdded = false;
            try
            {
                var stmt = lease.Stmt!;
                var pStmt = lease.StmtPtr;
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref stmtAdded); pStmt = stmt.DangerousGetHandle(); }
                if (BindAndStepInsert(db, state, stmt, pStmt, compiled, prepared, nowUtf8, needRowid, out rowid, forkSource, compact, dictId) is { } stepErr) { return MapWriteError(stepErr); }
                if (pStmt != 0) { healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; wasReset = healthy; }
                else { healthy = true; }
            }
            finally
            {
                if (stmtAdded) { lease.Stmt!.DangerousRelease(); }
                lease.Return(healthy, alreadyReset: wasReset);
            }
        }

        if (needRowid)
        {
            var ftsErr = hasFtsUtf8
                ? ExecuteFtsUpsertRawUtf8(db, state, compiled, rowid, prepared.Id, prepared.SearchTextUtf8.AsSpan(0, prepared.SearchTextUtf8Length), isFreshInsert: true)
                : ExecuteFtsUpsertRaw(db, state, compiled, rowid, prepared.Id, prepared.SearchText, isFreshInsert: true);
            if (ftsErr is { } err) { return MapWriteError(err); }
        }

        if (forkSource is not null) { return forkSource; }
        var rawData = DocumentCodec.BuildSnapshotAndRawJsonForPrepared(compiled, prepared, nowUtf8, out snapshotUtf8, out dataBytes);
        var ts = new DateTimeOffset(utcNow.UtcDateTime, TimeSpan.Zero);
        return new StoredDocument(prepared.Id, ts, ts, rawData);
    }

    private static unsafe SqliteWriteOutcome? BindAndStepInsert(
        sqlite3 db, RawHandleState? state, sqlite3_stmt stmt, nint pStmt, CompiledCollection compiled,
        PreparedDocument prepared, ReadOnlySpan<byte> nowUtf8, bool needRowid, out long rowid, StoredDocument? forkSource, bool compactStorage, ulong dictId)
    {
        rowid = 0;
        if (pStmt != 0)
        {
            var dbAdded = false;
            try
            {
                nint pDb = state?.DbPtr ?? 0;
                if (needRowid && pDb == 0) { db.DangerousAddRef(ref dbAdded); pDb = db.DangerousGetHandle(); }
                Span<byte> idBuf = stackalloc byte[128];
                var rawUtf8 = prepared.GetSourceUtf8Span();
                fixed (byte* pRaw = rawUtf8)
                fixed (byte* pNow = nowUtf8)
                {
                    _ = pRaw; _ = pNow;
                    if (prepared.Id.Length <= 128 && Ascii.FromUtf16(prepared.Id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 1, idBuf[..idLen]); }
                    else { NativeSqlite.BindText(pStmt, 1, prepared.Id); }
                    if (forkSource is null)
                    {
                        NativeSqlite.BindUtf8Static(pStmt, 2, nowUtf8);
                        NativeSqlite.BindUtf8Static(pStmt, 3, nowUtf8);
                    }
                    else
                    {
                        NativeSqlite.BindText(pStmt, 2, QueryCompiler.FormatTimestamp(forkSource.CreatedAt));
                        NativeSqlite.BindText(pStmt, 3, QueryCompiler.FormatTimestamp(forkSource.UpdatedAt));
                    }
                    BindPreparedColumnsNative(pStmt, compiled, prepared, rawUtf8, startIndex: 4, compactStorage: compactStorage, dictId: dictId);
                    var rc = state is { HasProgressHandler: false } ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                    if (rc != raw.SQLITE_DONE) { return SqliteRaw.MapError(db, rc); }
                }
                if (needRowid) { rowid = NativeSqlite.LastInsertRowid(pDb); }
                return null;
            }
            finally { if (dbAdded) { db.DangerousRelease(); } }
        }

        raw.sqlite3_bind_text(stmt, 1, prepared.Id);
        if (forkSource is null)
        {
            SqliteRaw.BindUtf8(stmt, 2, nowUtf8);
            SqliteRaw.BindUtf8(stmt, 3, nowUtf8);
        }
        else
        {
            raw.sqlite3_bind_text(stmt, 2, QueryCompiler.FormatTimestamp(forkSource.CreatedAt));
            raw.sqlite3_bind_text(stmt, 3, QueryCompiler.FormatTimestamp(forkSource.UpdatedAt));
        }
        BindPreparedColumns(stmt, compiled, prepared, startIndex: 4, compactStorage: compactStorage, dictId: dictId);
        if (SqliteRaw.StepDone(db, stmt) is { } err) { return err; }
        if (needRowid) { rowid = raw.sqlite3_last_insert_rowid(db); }
        return null;
    }

    private async ValueTask<WriteDocumentOutcome> UpdateInTransactionAsync(
        SqliteConnection conn, SqliteTransaction tx, DbLeaseSlot? slot, string databaseKey, CompiledSchemaCatalog catalog,
        CompiledCollection compiled, string id, JsonElement payload, bool partial, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage); }

        if (partial && compiled.Schema.Mode != CollectionMode.Schemaless && CheckPayloadText(payload) is null
            && (!compiled.HasUniqueGroups || slot?.DisplacedUniquesState == 1))
        {
            var db = SqliteRaw.GetHandle(conn);
            var state = SqliteAdapter.GetPooledHandleState(db);
            if (TryCompileFastDirectPatch(compiled, payload, out var fastPatch))
            {
                var now = QueryCompiler.FormatTimestamp(NextWriteTimestamp(databaseKey, db));
                var directOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, ref fastPatch, now, out _, cancellationToken);
                if (directOutcome is StoredDocument updatedDoc) { ObserveWriteTimestamp(databaseKey, updatedDoc.UpdatedAt); }
                return directOutcome;
            }
            if (CompileBulkPatch(compiled, payload) is CompiledBulkPatch compiledPatch
                && !compiledPatch.TouchesExtras && (!compiledPatch.TouchesSearchable || !compiled.HasSearchableFields)
                && CheckPatchedTypedText(compiled, compiledPatch) is null)
            {
                var now = QueryCompiler.FormatTimestamp(NextWriteTimestamp(databaseKey, db));
                var directOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, compiledPatch, now, out _, cancellationToken, databaseKey);
                if (directOutcome is StoredDocument updatedDoc) { ObserveWriteTimestamp(databaseKey, updatedDoc.UpdatedAt); }
                return directOutcome;
            }
        }

        var existingOutcome = await FetchSingleAsync(conn, tx, compiled, id, cancellationToken).ConfigureAwait(false);
        return existingOutcome switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument existing => await ExecuteUpdateWithExistingAsync(conn, tx, slot, catalog, compiled, id, payload, partial, existing, cancellationToken, databaseKey).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdateWithExistingAsync(
        SqliteConnection conn, SqliteTransaction tx, DbLeaseSlot? slot, CompiledSchemaCatalog catalog,
        CompiledCollection compiled, string id, JsonElement payload, bool partial, StoredDocument existing, CancellationToken cancellationToken, string? databaseKey = null)
    {
        var key = databaseKey ?? slot?.DatabaseKey;
        ObserveWriteTimestamp(key, existing.UpdatedAt);
        if (CheckPayloadText(payload) is { } badText) { return badText; }
        if (partial && compiled.Schema.Mode != CollectionMode.Schemaless) { return await ExecutePartialTypedUpdateAsync(conn, tx, slot, key, catalog, compiled, id, payload, existing, cancellationToken).ConfigureAwait(false); }

        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, id, payload, partial, existing.Data, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared when CheckTypedText(compiled.Schema, payload, partial, prepared) is { } nul => nul,
            PreparedDocument prepared => await ExecuteUpdatePreparedAsync(conn, tx, slot, key, catalog, compiled, prepared, existing.CreatedAt, existing.Data, knownRowid: null, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecutePartialTypedUpdateAsync(
        SqliteConnection conn, SqliteTransaction tx, DbLeaseSlot? slot, string? databaseKey, CompiledSchemaCatalog catalog,
        CompiledCollection compiled, string id, JsonElement payload, StoredDocument existing, CancellationToken cancellationToken)
    {
        if (payload.ValueKind != JsonValueKind.Object) { return new EngineValidationFailure("Document payload must be a JSON object."); }

        var patchOutcome = CompileBulkPatch(compiled, payload);
        if (patchOutcome is EngineValidationFailure invalid) { return invalid; }

        var compiledPatch = patchOutcome switch
        {
            CompiledBulkPatch p => p,
            EngineValidationFailure => new CompiledBulkPatch([], [], [], false, false),
        };
        if (CheckPatchedTypedText(compiled, compiledPatch) is { } nul) { return nul; }

        var released = await CaptureUniqueValuesIfNeededAsync(conn, tx, slot, compiled, id, cancellationToken).ConfigureAwait(false);
        if (released.Failure is { } captureFailure) { return captureFailure; }

        var nextData = new Dictionary<string, JsonElement>(existing.Data.Count + compiledPatch.ExtraSets.Count, StringComparer.Ordinal);
        foreach (var kvp in existing.Data) { nextData[kvp.Key] = kvp.Value; }
        for (var i = 0; i < compiledPatch.TypedColumns.Count; i++)
        {
            var col = compiledPatch.TypedColumns[i];
            nextData[col.Name] = col.Element;
        }

        string? nextExtraJson = null;
        if (compiledPatch.TouchesExtras)
        {
            foreach (var kvp in compiledPatch.ExtraSets) { nextData[kvp.Key] = kvp.Value; }
            foreach (var removedKey in compiledPatch.ExtraUnsets) { nextData.Remove(removedKey); }

            var extras = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var kvp in nextData)
            {
                if (!compiled.FieldMap.ContainsKey(kvp.Key)) { extras[kvp.Key] = kvp.Value; }
            }
            nextExtraJson = extras.Count == 0 ? "{}" : EngineJson.SerializeObject(extras);
        }

        string? newSearchText = null;
        var updateFts = false;
        if (compiledPatch.TouchesSearchable && compiled.HasFtsTable && compiled.HasSearchableFields)
        {
            var previousSearchText = DocumentCodec.ComputeSearchText(compiled, existing.Data);
            var candidateSearchText = DocumentCodec.ComputeSearchText(compiled, nextData);
            if (!string.Equals(previousSearchText, candidateSearchText, StringComparison.Ordinal))
            {
                updateFts = true;
                newSearchText = candidateSearchText;
            }
        }

        var db = SqliteRaw.GetHandle(conn);
        var now = QueryCompiler.FormatTimestamp(NextWriteTimestamp(databaseKey, db));
        var setSql = new StringBuilder("_updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?2"));
        var paramIndex = 3;
        for (var i = 0; i < compiledPatch.TypedColumns.Count; i++) { setSql.Append(", ").Append(compiledPatch.TypedColumns[i].QuotedColumn).Append(" = ?").Append(paramIndex++); }
        if (compiledPatch.TouchesExtras) { setSql.Append(", _extra = ?").Append(paramIndex); }

        var sql = $"UPDATE {compiled.QuotedTable} SET {setSql} WHERE id = ?1 RETURNING {compiled.ReturningColumns}, rowid;";
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr) { return MapWriteError(prepErr); }

        StoredDocument? stored;
        long rowid;
        var healthy = false;
        try
        {
            var compact = CompactStorageEnabled;
            var dictId = compact ? GetCollectionDictIdRaw(db, databaseKey, compiled) : 0UL;
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            raw.sqlite3_bind_text(stmt, 2, now);
            var idx = 3;
            for (var i = 0; i < compiledPatch.TypedColumns.Count; i++) { BindPatchedColumnValue(stmt, idx++, compiled, compiledPatch.TypedColumns[i], compact, dictId); }
            if (compiledPatch.TouchesExtras) { CompactWriteHelpers.BindCompactJsonString(stmt, idx, nextExtraJson!, compact && !compiled.HasLegacyExpressionIndexOnColumn("_extra"), dictId); }

            if (StepReturningRow(db, stmt, compiled, out stored, out rowid) is { } stepErr) { return MapWriteError(stepErr); }
            healthy = true;
        }
        finally { lease.Return(healthy); }

        if (stored is null) { return new StorageFailure("Document update did not return the stored row."); }
        ObserveWriteTimestamp(databaseKey, stored.UpdatedAt);

        if (updateFts && rowid != 0)
        {
            var ftsErr = newSearchText!.Length == 0
                ? ExecuteFtsDeleteRaw(db, compiled, rowid)
                : ExecuteFtsUpsertRaw(db, compiled, rowid, id, newSearchText);
            if (ftsErr is { } err) { return MapWriteError(err); }
        }

        return await FinishUpdatedRowAsync(conn, tx, catalog, compiled, released, stored, id, now, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdatePreparedAsync(
        SqliteConnection conn, SqliteTransaction tx, DbLeaseSlot? slot, string? databaseKey, CompiledSchemaCatalog catalog,
        CompiledCollection compiled, PreparedDocument prepared, DateTimeOffset existingCreatedAt,
        IReadOnlyDictionary<string, JsonElement>? existingData, long? knownRowid, CancellationToken cancellationToken)
    {
        _ = existingCreatedAt;
        var released = await CaptureUniqueValuesIfNeededAsync(conn, tx, slot, compiled, prepared.Id, cancellationToken).ConfigureAwait(false);
        if (released.Failure is { } captureFailure) { return captureFailure; }

        var updateFts = compiled.HasFtsTable && compiled.HasSearchableFields
            && (existingData is null || !string.Equals(DocumentCodec.ComputeSearchText(compiled, existingData), prepared.SearchText, StringComparison.Ordinal));

        var db = SqliteRaw.GetHandle(conn);
        var now = QueryCompiler.FormatTimestamp(NextWriteTimestamp(databaseKey, db));
        if (SqliteRaw.RentStatement(db, compiled.UpdateReturningPositionalSql, out var lease) is { } prepErr) { return MapWriteError(prepErr); }

        StoredDocument? stored;
        long rowid = knownRowid ?? 0;
        var healthy = false;
        try
        {
            var compact = CompactStorageEnabled;
            var dictId = compact ? GetCollectionDictIdRaw(db, databaseKey, compiled) : 0UL;
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, prepared.Id);
            raw.sqlite3_bind_text(stmt, 2, now);
            BindPreparedColumns(stmt, compiled, prepared, startIndex: 3, compactStorage: compact, dictId: dictId);
            if (StepReturningRow(db, stmt, compiled, out stored, out var returnedRowid) is { } stepErr) { return MapWriteError(stepErr); }
            if (returnedRowid != 0) { rowid = returnedRowid; }
            healthy = true;
        }
        finally { lease.Return(healthy); }

        if (stored is null) { return new StorageFailure("Document update did not return the stored row."); }
        ObserveWriteTimestamp(databaseKey, stored.UpdatedAt);

        if (updateFts && rowid != 0)
        {
            var ftsErr = prepared.SearchTextUtf8Length > 0
                ? ExecuteFtsUpsertRawUtf8(db, state: null, compiled, rowid, prepared.Id, prepared.SearchTextUtf8.AsSpan(0, prepared.SearchTextUtf8Length))
                : prepared.SearchText.Length == 0
                    ? ExecuteFtsDeleteRaw(db, compiled, rowid)
                    : ExecuteFtsUpsertRaw(db, compiled, rowid, prepared.Id, prepared.SearchText);
            if (ftsErr is { } err) { return MapWriteError(err); }
        }

        return await FinishUpdatedRowAsync(conn, tx, catalog, compiled, released, stored, prepared.Id, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WriteDocumentOutcome> FinishUpdatedRowAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledSchemaCatalog catalog, CompiledCollection compiled,
        UniqueCapture released, StoredDocument stored, string id, string now, CancellationToken cancellationToken)
    {
        if (released.Row is not { Groups.Count: > 0 } previous) { return stored; }
        var reinstated = await OpLogApplier.ReinstateReleasedAsync(conn, tx, catalog.Schemas, compiled.Schema, previous, id, now, cancellationToken).ConfigureAwait(false);
        return reinstated switch
        {
            StorageFailure reinstateFailure => reinstateFailure,
            RowsReinstated { Count: > 0 } => await ReadWrittenAsync(conn, tx, compiled, id, cancellationToken).ConfigureAwait(false),
            RowsReinstated => stored,
        };
    }

    private static async ValueTask<WriteDocumentOutcome> ReadWrittenAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledCollection compiled, string id, CancellationToken cancellationToken) =>
        await FetchSingleAsync(conn, tx, compiled, id, cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument doc => doc,
            DocumentNotFound nf => nf,
            StorageFailure f => f,
        };

    private static SqliteWriteOutcome? StepReturningRow(sqlite3 db, sqlite3_stmt stmt, CompiledCollection compiled, out StoredDocument? doc, out long rowid)
    {
        doc = null;
        rowid = 0;
        var rc = raw.sqlite3_step(stmt);
        if (rc == raw.SQLITE_DONE) { return null; }
        if (rc != raw.SQLITE_ROW) { return SqliteRaw.MapError(db, rc); }
        doc = DocumentCodec.ReadRowRaw(compiled, stmt);
        rowid = raw.sqlite3_column_int64(stmt, compiled.SelectColumnCount);
        var doneRc = raw.sqlite3_step(stmt);
        return doneRc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, doneRc);
    }

    private static SqliteWriteOutcome? StepReturningDocOnlyNative(
        sqlite3 db, sqlite3_stmt stmt, nint pStmt, CompiledCollection compiled,
        out StoredDocument? doc, out string createdAtText)
    {
        doc = null;
        createdAtText = string.Empty;
        var rc = NativeSqlite.Step(pStmt);
        if (rc == raw.SQLITE_DONE) { return null; }
        if (rc != raw.SQLITE_ROW) { return SqliteRaw.MapError(db, rc); }

        doc = DocumentCodec.ReadRowRaw(compiled, stmt, pStmt);
        var createdSpan = NativeSqlite.ColumnBlobSpan(pStmt, 1);
        createdAtText = createdSpan.Length == 28 && createdSpan[4] == (byte)'-' && createdSpan[10] == (byte)'T' && createdSpan[27] == (byte)'Z'
            ? Encoding.UTF8.GetString(createdSpan)
            : QueryCompiler.FormatTimestamp(doc.CreatedAt);
        var doneRc = NativeSqlite.Step(pStmt);
        return doneRc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, doneRc);
    }

    private static SqliteWriteOutcome? StepReturningDocOnly(
        sqlite3 db, sqlite3_stmt stmt, CompiledCollection compiled,
        out StoredDocument? doc, out string createdAtText)
    {
        if (NativeSqlite.IsAvailable)
        {
            var added = false;
            try
            {
                stmt.DangerousAddRef(ref added);
                return StepReturningDocOnlyNative(db, stmt, stmt.DangerousGetHandle(), compiled, out doc, out createdAtText);
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }

        doc = null;
        createdAtText = string.Empty;
        var rc = raw.sqlite3_step(stmt);
        if (rc == raw.SQLITE_DONE) { return null; }
        if (rc != raw.SQLITE_ROW) { return SqliteRaw.MapError(db, rc); }

        doc = DocumentCodec.ReadRowRaw(compiled, stmt);
        var createdSpan = raw.sqlite3_column_blob(stmt, 1);
        createdAtText = createdSpan.Length == 28 && createdSpan[4] == (byte)'-' && createdSpan[10] == (byte)'T' && createdSpan[27] == (byte)'Z'
            ? Encoding.UTF8.GetString(createdSpan)
            : QueryCompiler.FormatTimestamp(doc.CreatedAt);
        var doneRc = raw.sqlite3_step(stmt);
        return doneRc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, doneRc);
    }

    private static SqliteWriteOutcome? ExecuteFtsUpsertRawUtf8(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, long rowid, string id, ReadOnlySpan<byte> contentUtf8, bool refresh = false, bool isFreshInsert = false)
    {
        if (compiled.IsContentlessFts) { return CompactWriteHelpers.ExecuteContentlessFtsUpsertRawUtf8(db, state, compiled, rowid, contentUtf8, isFreshInsert); }
        var sql = refresh ? compiled.FtsRefreshPositionalSql : compiled.FtsUpsertPositionalSql;
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
            var healthy = false;
            try
            {
                if (BindAndStepFtsUtf8(db, stmt, pStmt, useFastStep, rowid, id, contentUtf8) is { } err) { return err; }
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
            if (BindAndStepFtsUtf8(db, stmt, pStmt, useFastStep, rowid, id, contentUtf8) is { } err) { return err; }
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

    private static unsafe SqliteWriteOutcome? BindAndStepFtsUtf8(sqlite3 db, sqlite3_stmt stmt, nint pStmt, bool useFastStep, long rowid, string id, ReadOnlySpan<byte> contentUtf8)
    {
        if (pStmt != 0)
        {
            Span<byte> idBuf = stackalloc byte[128];
            fixed (byte* pContent = contentUtf8)
            {
                _ = pContent;
                NativeSqlite.BindInt64(pStmt, 1, rowid);
                if (id.Length <= 128 && Ascii.FromUtf16(id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 2, idBuf[..idLen]); }
                else { NativeSqlite.BindText(pStmt, 2, id); }
                NativeSqlite.BindUtf8Static(pStmt, 3, contentUtf8);
                var rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                return rc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, rc);
            }
        }
        raw.sqlite3_bind_int64(stmt, 1, rowid);
        raw.sqlite3_bind_text(stmt, 2, id);
        SqliteRaw.BindUtf8(stmt, 3, contentUtf8);
        return SqliteRaw.StepDone(db, stmt);
    }

    private static SqliteWriteOutcome? ExecuteFtsUpsertRaw(sqlite3 db, CompiledCollection compiled, long rowid, string id, string content) =>
        ExecuteFtsUpsertRaw(db, SqliteAdapter.GetPooledHandleState(db), compiled, rowid, id, content);

    private static SqliteWriteOutcome? ExecuteFtsUpsertRaw(sqlite3 db, RawHandleState? state, CompiledCollection compiled, long rowid, string id, string content, bool refresh = false, bool isFreshInsert = false)
    {
        if (compiled.IsContentlessFts) { return CompactWriteHelpers.ExecuteContentlessFtsUpsertRaw(db, state, compiled, rowid, content, isFreshInsert); }
        var sql = refresh ? compiled.FtsRefreshPositionalSql : compiled.FtsUpsertPositionalSql;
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
                NativeSqlite.BindText(pStmt, 2, id);
                NativeSqlite.BindText(pStmt, 3, content);
                var rc = state is { HasProgressHandler: false } ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                if (rc != raw.SQLITE_DONE) { return SqliteRaw.MapError(db, rc); }
                healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                wasReset = healthy;
                return null;
            }
            raw.sqlite3_bind_int64(stmt, 1, rowid);
            raw.sqlite3_bind_text(stmt, 2, id);
            raw.sqlite3_bind_text(stmt, 3, content);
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

    private static SqliteWriteOutcome? ExecuteFtsDeleteRaw(sqlite3 db, CompiledCollection compiled, long rowid) =>
        CompactWriteHelpers.ExecuteFtsDeleteRaw(db, SqliteAdapter.GetPooledHandleState(db), compiled, rowid);

    private static SqliteWriteOutcome? ExecuteFtsDeleteRaw(sqlite3 db, RawHandleState? state, CompiledCollection compiled, long rowid) =>
        CompactWriteHelpers.ExecuteFtsDeleteRaw(db, state, compiled, rowid);

    private readonly record struct UniqueCapture(DisplacedRow? Row, StorageFailure? Failure);

    private static async ValueTask<UniqueCapture> CaptureUniqueValuesIfNeededAsync(
        SqliteConnection conn, SqliteTransaction tx, DbLeaseSlot? slot, CompiledCollection compiled, string id, CancellationToken cancellationToken)
    {
        if (!compiled.HasUniqueGroups) { return new UniqueCapture(null, null); }
        switch (await OpLogApplier.HasDisplacedUniquesAsync(conn, tx, slot, cancellationToken).ConfigureAwait(false))
        {
            case bool present when !present: return new UniqueCapture(null, null);
            case bool: break;
            case StorageFailure f: return new UniqueCapture(null, f);
        }
        return await OpLogApplier.CaptureUniqueValuesAsync(conn, tx, compiled.Schema, id, cancellationToken).ConfigureAwait(false) switch
        {
            DisplacedRow row => new UniqueCapture(row, null),
            StorageFailure failure => new UniqueCapture(null, failure),
        };
    }

    private async ValueTask<DeleteDocumentOutcome> DeleteInTransactionAsync(
        SqliteConnection conn, SqliteTransaction tx, DbLeaseSlot? slot, CompiledSchemaCatalog catalog,
        CompiledCollection compiled, string id, long deleteHlc, CancellationToken cancellationToken, long? knownRowid = null, string? databaseKey = null)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return new DocumentNotFound(compiled.Schema.Name, id); }

        var key = databaseKey ?? slot?.DatabaseKey;
        var needReinstate = false;
        if (compiled.HasUniqueGroups)
        {
            switch (await OpLogApplier.HasDisplacedUniquesAsync(conn, tx, slot, cancellationToken).ConfigureAwait(false))
            {
                case bool present: needReinstate = present; break;
                case StorageFailure f: return f;
            }
        }

        var db = SqliteRaw.GetHandle(conn);
        if (!compiled.HasDeleteChildren && !needReinstate && !compiled.HasRefFields)
        {
            var fastOutcome = DeleteFastRaw(conn, compiled, id, knownRowid, cancellationToken);
            if (fastOutcome is DocumentDeleted) { _ = NextWriteTimestamp(key, db); }
            return fastOutcome;
        }

        long liveRowid;
        if (knownRowid is { } providedRowid) { liveRowid = providedRowid; }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SqliteRaw.RentStatement(db, compiled.LookupRowidSql, out var lookupLease) is { } prepErr) { return MapDeleteError(prepErr); }
            var healthy = false;
            try
            {
                var stmt = lookupLease.Stmt!;
                raw.sqlite3_bind_text(stmt, 1, id);
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW) { liveRowid = raw.sqlite3_column_int64(stmt, 0); healthy = true; }
                else if (rc == raw.SQLITE_DONE) { healthy = true; return new DocumentNotFound(compiled.Schema.Name, id); }
                else { return MapDeleteError(SqliteRaw.MapError(db, rc)); }
            }
            finally { lookupLease.Return(healthy); }
        }

        DisplacedRow? releasedRow = null;
        if (needReinstate)
        {
            switch (await OpLogApplier.CaptureUniqueValuesAsync(conn, tx, compiled.Schema, id, cancellationToken).ConfigureAwait(false))
            {
                case DisplacedRow row: releasedRow = row; break;
                case StorageFailure f: return f;
            }
        }

        IReadOnlyDictionary<string, string>? deletedRefs = null;
        if (compiled.HasRefFields)
        {
            switch (await ReadDeletedRefsAsync(conn, tx, compiled.Schema, liveRowid, cancellationToken).ConfigureAwait(false))
            {
                case DeletedRefs found: deletedRefs = found.Values; break;
                case StorageFailure f: return f;
            }
        }

        FtsIndex.PendingRefresh? refresh = null;
        if (compiled.HasDeleteChildren)
        {
            refresh = new FtsIndex.PendingRefresh();
            var children = await OpLogApplier.PrepareDeleteAsync(conn, tx, catalog.DeleteChildren, compiled.Schema.Name, id, deleteHlc, nodeId, refresh, cancellationToken).ConfigureAwait(false);
            if (MapDeleteFailure(children) is { } failure) { return failure; }
        }
        if (ExecuteDeleteByIdRaw(db, compiled, id, out var changes) is { } deleteErr) { return MapDeleteError(deleteErr); }
        if (changes == 0) { return new DocumentNotFound(compiled.Schema.Name, id); }
        if (compiled.HasFtsTable && compiled.HasSearchableFields && ExecuteFtsDeleteRaw(db, compiled, liveRowid) is { } ftsErr) { return MapDeleteError(ftsErr); }

        if (refresh is not null && MapDeleteFailure(await refresh.ApplyAsync(conn, tx, cancellationToken).ConfigureAwait(false)) is { } refreshFailure) { return refreshFailure; }
        var deletedAt = NextWriteTimestamp(key, db);
        if (releasedRow is { Groups.Count: > 0 } previous)
        {
            var now = QueryCompiler.FormatTimestamp(deletedAt);
            var reinstated = await OpLogApplier.ReinstateReleasedAsync(conn, tx, catalog.Schemas, compiled.Schema, previous, id, now, cancellationToken).ConfigureAwait(false);
            if (reinstated is StorageFailure reinstateFailure) { return reinstateFailure; }
        }

        return new DocumentDeleted(compiled.Schema.Name, id) { Refs = deletedRefs };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindTypedValueNative(nint pStmt, int index, in TypedSqlValue tv, ReadOnlySpan<byte> rawUtf8)
    {
        switch (tv.Kind)
        {
            case TypedSqlValue.KindNull: NativeSqlite.BindNull(pStmt, index); break;
            case TypedSqlValue.KindInt64: NativeSqlite.BindInt64(pStmt, index, tv.IntValue); break;
            case TypedSqlValue.KindDouble: NativeSqlite.BindDouble(pStmt, index, tv.DoubleValue); break;
            case TypedSqlValue.KindText: NativeSqlite.BindText(pStmt, index, tv.TextValue!); break;
            case TypedSqlValue.KindUtf8Slice: NativeSqlite.BindUtf8Static(pStmt, index, rawUtf8.Slice(tv.RawStart, tv.RawLength)); break;
        }
    }

    private static void BindTypedValue(sqlite3_stmt stmt, int index, in TypedSqlValue tv, ReadOnlySpan<byte> rawUtf8)
    {
        switch (tv.Kind)
        {
            case TypedSqlValue.KindNull: raw.sqlite3_bind_null(stmt, index); break;
            case TypedSqlValue.KindInt64: raw.sqlite3_bind_int64(stmt, index, tv.IntValue); break;
            case TypedSqlValue.KindDouble: raw.sqlite3_bind_double(stmt, index, tv.DoubleValue); break;
            case TypedSqlValue.KindText: raw.sqlite3_bind_text(stmt, index, tv.TextValue!); break;
            case TypedSqlValue.KindUtf8Slice: SqliteRaw.BindUtf8(stmt, index, rawUtf8.Slice(tv.RawStart, tv.RawLength)); break;
        }
    }

    private static void BindPreparedColumnsNative(nint pStmt, CompiledCollection compiled, PreparedDocument prepared, ReadOnlySpan<byte> rawUtf8, int startIndex, bool skipExtraBind = false, bool compactStorage = false, ulong dictId = 0)
    {
        if (compactStorage) { BindPreparedColumnsCompactNative(pStmt, compiled, prepared, rawUtf8, startIndex, skipExtraBind, dictId); return; }
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless) { NativeSqlite.BindText(pStmt, startIndex, prepared.FullDataJson); return; }
        var fieldCount = schema.Fields.Count;
        if (prepared.TypedValues is { } typedValues) { for (var i = 0; i < fieldCount; i++) { BindTypedValueNative(pStmt, startIndex + i, in typedValues[i], rawUtf8); } }
        else
        {
            var colValues = prepared.ColumnValues;
            for (var i = 0; i < fieldCount; i++) { NativeSqlite.BindValue(pStmt, startIndex + i, colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(schema.Fields[i].Name)); }
        }
        if (!skipExtraBind && schema.Mode == CollectionMode.Hybrid)
        {
            if (ReferenceEquals(prepared.ExtraJson, "{}") || prepared.ExtraJson == "{}") { NativeSqlite.BindUtf8Static(pStmt, startIndex + fieldCount, "{}"u8); }
            else { NativeSqlite.BindText(pStmt, startIndex + fieldCount, prepared.ExtraJson); }
        }
    }

    private static void BindPreparedColumns(sqlite3_stmt stmt, CompiledCollection compiled, PreparedDocument prepared, int startIndex, bool compactStorage = false, ulong dictId = 0)
    {
        if (compactStorage) { BindPreparedColumnsCompact(stmt, compiled, prepared, startIndex, dictId); return; }
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless) { raw.sqlite3_bind_text(stmt, startIndex, prepared.FullDataJson); return; }
        var fieldCount = schema.Fields.Count;
        if (prepared.TypedValues is { } typedValues) { var rawUtf8 = prepared.GetSourceUtf8Span(); for (var i = 0; i < fieldCount; i++) { BindTypedValue(stmt, startIndex + i, in typedValues[i], rawUtf8); } }
        else
        {
            var colValues = prepared.ColumnValues;
            for (var i = 0; i < fieldCount; i++) { SqliteRaw.BindValue(stmt, startIndex + i, colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(schema.Fields[i].Name)); }
        }
        if (schema.Mode == CollectionMode.Hybrid) { raw.sqlite3_bind_text(stmt, startIndex + fieldCount, prepared.ExtraJson); }
    }

    private static DeleteDocumentOutcome? MapDeleteFailure(SqliteWriteOutcome outcome) =>
        outcome is int ? (DeleteDocumentOutcome?)null : MapDeleteError(outcome);

    private static DeleteDocumentOutcome MapDeleteError(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new StorageFailure("Unexpected delete outcome."),
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static WriteDocumentOutcome MapWriteError(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new StorageFailure("Unexpected write outcome."),
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
