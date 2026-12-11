using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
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

    private static EngineValidationFailure? CheckPayloadText(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var rawBytes = JsonMarshal.GetRawUtf8Value(payload);
        if (!Utf8.IsValid(rawBytes))
        {
            return new EngineValidationFailure("Document payload is not valid UTF-8.");
        }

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

    private static EngineValidationFailure? CheckTypedText(CollectionDefinition schema, JsonElement payload, bool partial, PreparedDocument prepared)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return null;
        }

        var colValues = prepared.ColumnValues;
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            var value = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(field.Name);
            if (field.Type is FieldType.Text or FieldType.Ref
                && value is string text
                && text.Contains('\0')
                && (!partial || payload.TryGetProperty(field.Name, out _)))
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
            if (col.SqlValue is string text
                && text.Contains('\0')
                && compiled.FieldMap.TryGetValue(col.Name, out var field)
                && field.Type is FieldType.Text or FieldType.Ref)
            {
                return new EngineValidationFailure($"Field '{field.Name}' contains a NUL character (U+0000); typed text fields cannot store it.");
            }
        }

        return null;
    }

    private ValueTask<WriteDocumentOutcome> InsertInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId))
        {
            return ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$."));
        }

        if (CheckPayloadText(payload) is { } badText)
        {
            return ValueTask.FromResult<WriteDocumentOutcome>(badText);
        }

        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure(invalid.Message)),
            PreparedDocument prepared when CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul => ValueTask.FromResult<WriteDocumentOutcome>(nul),
            PreparedDocument prepared => ValueTask.FromResult(ExecuteInsertPrepared(conn, tx, compiled, prepared, cancellationToken)),
        };
    }

    private WriteDocumentOutcome ExecuteInsertPrepared(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        PreparedDocument prepared,
        CancellationToken cancellationToken)
    {
        _ = tx;
        cancellationToken.ThrowIfCancellationRequested();

        var utcNow = timeProvider.GetUtcNow().ToUniversalTime();
        var now = QueryCompiler.FormatTimestamp(utcNow);
        var db = SqliteRaw.GetHandle(conn);
        var useDirect = prepared.MaterializedData is not null;
        var sql = useDirect ? compiled.InsertPositionalSql : compiled.InsertReturningPositionalSql;
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr) { return MapWriteError(prepErr); }

        StoredDocument? stored;
        long rowid;
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, prepared.Id);
            raw.sqlite3_bind_text(stmt, 2, now);
            raw.sqlite3_bind_text(stmt, 3, now);
            BindPreparedColumns(stmt, compiled, prepared, startIndex: 4);
            if (useDirect)
            {
                if (SqliteRaw.StepDone(db, stmt) is { } stepErr) { return MapWriteError(stepErr); }
                rowid = compiled.HasSearchableFields ? raw.sqlite3_last_insert_rowid(db) : 0;
                stored = new StoredDocument(prepared.Id, utcNow, utcNow, prepared.MaterializedData!);
            }
            else if (StepReturningRow(db, stmt, compiled, out stored, out rowid) is { } stepErr) { return MapWriteError(stepErr); }
            healthy = true;
        }
        finally { lease.Return(healthy); }

        if (stored is null) { return new StorageFailure("Document insert did not return the stored row."); }
        if (compiled.HasSearchableFields && prepared.SearchText.Length > 0 && ExecuteFtsUpsertRaw(db, compiled, rowid, prepared.Id, prepared.SearchText) is { } ftsErr)
        {
            return MapWriteError(ftsErr);
        }

        return stored;
    }

    private async ValueTask<WriteDocumentOutcome> UpdateInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new EngineValidationFailure("Invalid document id.");
        }

        var existingOutcome = await FetchSingleAsync(conn, tx, compiled, id, cancellationToken).ConfigureAwait(false);
        return existingOutcome switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument existing => await ExecuteUpdateWithExistingAsync(conn, tx, slot, catalog, compiled, id, payload, partial, existing, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdateWithExistingAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        string id,
        JsonElement payload,
        bool partial,
        StoredDocument existing,
        CancellationToken cancellationToken)
    {
        if (CheckPayloadText(payload) is { } badText)
        {
            return badText;
        }

        if (partial && compiled.Schema.Mode != CollectionMode.Schemaless)
        {
            return await ExecutePartialTypedUpdateAsync(conn, tx, slot, catalog, compiled, id, payload, existing, cancellationToken).ConfigureAwait(false);
        }

        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, id, payload, partial, existing.Data, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared when CheckTypedText(compiled.Schema, payload, partial, prepared) is { } nul => nul,
            PreparedDocument prepared => await ExecuteUpdatePreparedAsync(conn, tx, slot, catalog, compiled, prepared, existing.CreatedAt, existing.Data, knownRowid: null, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecutePartialTypedUpdateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        string id,
        JsonElement payload,
        StoredDocument existing,
        CancellationToken cancellationToken)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return new EngineValidationFailure("Document payload must be a JSON object.");
        }

        var patchOutcome = CompileBulkPatch(compiled, payload);
        if (patchOutcome is EngineValidationFailure invalid)
        {
            return invalid;
        }

        var compiledPatch = patchOutcome switch
        {
            CompiledBulkPatch p => p,
            EngineValidationFailure => new CompiledBulkPatch([], [], [], false, false),
        };
        if (CheckPatchedTypedText(compiled, compiledPatch) is { } nul)
        {
            return nul;
        }

        var released = await CaptureUniqueValuesIfNeededAsync(conn, tx, slot, compiled, id, cancellationToken).ConfigureAwait(false);
        if (released.Failure is { } captureFailure)
        {
            return captureFailure;
        }

        var nextData = new Dictionary<string, JsonElement>(existing.Data.Count + compiledPatch.ExtraSets.Count, StringComparer.Ordinal);
        foreach (var kvp in existing.Data)
        {
            nextData[kvp.Key] = kvp.Value;
        }

        for (var i = 0; i < compiledPatch.TypedColumns.Count; i++)
        {
            var col = compiledPatch.TypedColumns[i];
            nextData[col.Name] = col.Element;
        }

        string? nextExtraJson = null;
        if (compiledPatch.TouchesExtras)
        {
            foreach (var kvp in compiledPatch.ExtraSets)
            {
                nextData[kvp.Key] = kvp.Value;
            }
            foreach (var removedKey in compiledPatch.ExtraUnsets)
            {
                nextData.Remove(removedKey);
            }

            var extras = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var kvp in nextData)
            {
                if (!compiled.FieldMap.ContainsKey(kvp.Key))
                {
                    extras[kvp.Key] = kvp.Value;
                }
            }
            nextExtraJson = extras.Count == 0 ? "{}" : EngineJson.SerializeObject(extras);
        }

        string? newSearchText = null;
        var updateFts = false;
        if (compiledPatch.TouchesSearchable && compiled.HasSearchableFields)
        {
            var previousSearchText = DocumentCodec.ComputeSearchText(compiled, existing.Data);
            var candidateSearchText = DocumentCodec.ComputeSearchText(compiled, nextData);
            if (!string.Equals(previousSearchText, candidateSearchText, StringComparison.Ordinal))
            {
                updateFts = true;
                newSearchText = candidateSearchText;
            }
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var setSql = new StringBuilder("_updated_at = ?2");
        var paramIndex = 3;
        for (var i = 0; i < compiledPatch.TypedColumns.Count; i++)
        {
            setSql.Append(", ").Append(compiledPatch.TypedColumns[i].QuotedColumn).Append(" = ?").Append(paramIndex++);
        }
        if (compiledPatch.TouchesExtras)
        {
            setSql.Append(", _extra = ?").Append(paramIndex);
        }

        var sql = $"UPDATE {compiled.QuotedTable} SET {setSql} WHERE id = ?1 RETURNING {compiled.ReturningColumns}, rowid;";
        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr)
        {
            return MapWriteError(prepErr);
        }

        StoredDocument? stored;
        long rowid;
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            raw.sqlite3_bind_text(stmt, 2, now);
            var idx = 3;
            for (var i = 0; i < compiledPatch.TypedColumns.Count; i++)
            {
                SqliteRaw.BindValue(stmt, idx++, compiledPatch.TypedColumns[i].SqlValue);
            }
            if (compiledPatch.TouchesExtras)
            {
                raw.sqlite3_bind_text(stmt, idx, nextExtraJson!);
            }

            if (StepReturningRow(db, stmt, compiled, out stored, out rowid) is { } stepErr)
            {
                return MapWriteError(stepErr);
            }

            healthy = true;
        }
        finally
        {
            lease.Return(healthy);
        }

        if (stored is null)
        {
            return new StorageFailure("Document update did not return the stored row.");
        }

        if (updateFts && rowid != 0)
        {
            var ftsErr = newSearchText!.Length == 0
                ? ExecuteFtsDeleteRaw(db, compiled, rowid)
                : ExecuteFtsUpsertRaw(db, compiled, rowid, id, newSearchText);
            if (ftsErr is { } err)
            {
                return MapWriteError(err);
            }
        }

        return await FinishUpdatedRowAsync(conn, tx, catalog, compiled, released, stored, id, now, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdatePreparedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        PreparedDocument prepared,
        DateTimeOffset existingCreatedAt,
        IReadOnlyDictionary<string, JsonElement>? existingData,
        long? knownRowid,
        CancellationToken cancellationToken)
    {
        _ = existingCreatedAt;
        var released = await CaptureUniqueValuesIfNeededAsync(conn, tx, slot, compiled, prepared.Id, cancellationToken).ConfigureAwait(false);
        if (released.Failure is { } captureFailure)
        {
            return captureFailure;
        }

        var updateFts = false;
        if (compiled.HasSearchableFields)
        {
            updateFts = existingData is null
                || !string.Equals(DocumentCodec.ComputeSearchText(compiled, existingData), prepared.SearchText, StringComparison.Ordinal);
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.RentStatement(db, compiled.UpdateReturningPositionalSql, out var lease) is { } prepErr)
        {
            return MapWriteError(prepErr);
        }

        StoredDocument? stored;
        long rowid = knownRowid ?? 0;
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, prepared.Id);
            raw.sqlite3_bind_text(stmt, 2, now);
            BindPreparedColumns(stmt, compiled, prepared, startIndex: 3);

            if (StepReturningRow(db, stmt, compiled, out stored, out var returnedRowid) is { } stepErr)
            {
                return MapWriteError(stepErr);
            }

            if (returnedRowid != 0)
            {
                rowid = returnedRowid;
            }
            healthy = true;
        }
        finally
        {
            lease.Return(healthy);
        }

        if (stored is null)
        {
            return new StorageFailure("Document update did not return the stored row.");
        }

        if (updateFts && rowid != 0)
        {
            var ftsErr = prepared.SearchText.Length == 0
                ? ExecuteFtsDeleteRaw(db, compiled, rowid)
                : ExecuteFtsUpsertRaw(db, compiled, rowid, prepared.Id, prepared.SearchText);
            if (ftsErr is { } err)
            {
                return MapWriteError(err);
            }
        }

        return await FinishUpdatedRowAsync(conn, tx, catalog, compiled, released, stored, prepared.Id, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WriteDocumentOutcome> FinishUpdatedRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        UniqueCapture released,
        StoredDocument stored,
        string id,
        string now,
        CancellationToken cancellationToken)
    {
        if (released.Row is not { Groups.Count: > 0 } previous)
        {
            return stored;
        }

        var reinstated = await OpLogApplier.ReinstateReleasedAsync(conn, tx, catalog.Schemas, compiled.Schema, previous, id, now, cancellationToken).ConfigureAwait(false);
        return reinstated switch
        {
            StorageFailure reinstateFailure => reinstateFailure,
            RowsReinstated { Count: > 0 } => await ReadWrittenAsync(conn, tx, compiled, id, cancellationToken).ConfigureAwait(false),
            RowsReinstated => stored,
        };
    }

    private static async ValueTask<WriteDocumentOutcome> ReadWrittenAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        string id,
        CancellationToken cancellationToken)
    {
        var fetched = await FetchSingleAsync(conn, tx, compiled, id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            StoredDocument doc => doc,
            DocumentNotFound nf => nf,
            StorageFailure f => f,
        };
    }

    private static SqliteWriteOutcome? StepReturningRow(
        sqlite3 db,
        sqlite3_stmt stmt,
        CompiledCollection compiled,
        out StoredDocument? doc,
        out long rowid)
    {
        doc = null;
        rowid = 0;
        var rc = raw.sqlite3_step(stmt);
        if (rc == raw.SQLITE_DONE)
        {
            return null;
        }
        if (rc != raw.SQLITE_ROW)
        {
            return SqliteRaw.MapError(db, rc);
        }

        doc = DocumentCodec.ReadRowRaw(compiled.Schema, stmt);
        rowid = raw.sqlite3_column_int64(stmt, compiled.SelectColumnCount);
        var doneRc = raw.sqlite3_step(stmt);
        return doneRc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, doneRc);
    }

    private static SqliteWriteOutcome? ExecuteFtsUpsertRaw(sqlite3 db, CompiledCollection compiled, long rowid, string id, string content)
    {
        if (SqliteRaw.RentStatement(db, compiled.FtsUpsertPositionalSql, out var lease) is { } prepErr) { return prepErr; }
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_int64(stmt, 1, rowid);
            raw.sqlite3_bind_text(stmt, 2, id);
            raw.sqlite3_bind_text(stmt, 3, content);
            var err = SqliteRaw.StepDone(db, stmt);
            healthy = err is null;
            return err;
        }
        finally { lease.Return(healthy); }
    }

    private static SqliteWriteOutcome? ExecuteFtsDeleteRaw(sqlite3 db, CompiledCollection compiled, long rowid)
    {
        if (SqliteRaw.RentStatement(db, compiled.FtsDeletePositionalSql, out var lease) is { } prepErr) { return prepErr; }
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

    private readonly record struct UniqueCapture(DisplacedRow? Row, StorageFailure? Failure);

    private static async ValueTask<UniqueCapture> CaptureUniqueValuesIfNeededAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledCollection compiled,
        string id,
        CancellationToken cancellationToken)
    {
        if (!compiled.HasUniqueGroups)
        {
            return new UniqueCapture(null, null);
        }

        var hasDisplaced = await OpLogApplier.HasDisplacedUniquesAsync(conn, tx, slot, cancellationToken).ConfigureAwait(false);
        switch (hasDisplaced)
        {
            case bool present when !present:
                return new UniqueCapture(null, null);
            case bool:
                break;
            case StorageFailure f:
                return new UniqueCapture(null, f);
        }

        var captured = await OpLogApplier.CaptureUniqueValuesAsync(conn, tx, compiled.Schema, id, cancellationToken).ConfigureAwait(false);
        return captured switch
        {
            DisplacedRow row => new UniqueCapture(row, null),
            StorageFailure failure => new UniqueCapture(null, failure),
        };
    }

    private async ValueTask<DeleteDocumentOutcome> DeleteInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        string id,
        long deleteHlc,
        CancellationToken cancellationToken,
        long? knownRowid = null)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new DocumentNotFound(compiled.Schema.Name, id);
        }

        var needReinstate = false;
        if (compiled.HasUniqueGroups)
        {
            var hasDisplaced = await OpLogApplier.HasDisplacedUniquesAsync(conn, tx, slot, cancellationToken).ConfigureAwait(false);
            switch (hasDisplaced)
            {
                case bool present:
                    needReinstate = present;
                    break;
                case StorageFailure f:
                    return f;
            }
        }

        if (!compiled.HasCascadeChildren && !needReinstate && !compiled.HasRefFields)
        {
            return DeleteFastRaw(conn, compiled, id, knownRowid, cancellationToken);
        }

        var db = SqliteRaw.GetHandle(conn);
        long liveRowid;
        if (knownRowid is { } providedRowid)
        {
            liveRowid = providedRowid;
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SqliteRaw.RentStatement(db, compiled.LookupRowidSql, out var lookupLease) is { } prepErr)
            {
                return MapDeleteError(prepErr);
            }

            var healthy = false;
            try
            {
                var stmt = lookupLease.Stmt!;
                raw.sqlite3_bind_text(stmt, 1, id);
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    liveRowid = raw.sqlite3_column_int64(stmt, 0);
                    healthy = true;
                }
                else if (rc == raw.SQLITE_DONE)
                {
                    healthy = true;
                    return new DocumentNotFound(compiled.Schema.Name, id);
                }
                else
                {
                    return MapDeleteError(SqliteRaw.MapError(db, rc));
                }
            }
            finally
            {
                lookupLease.Return(healthy);
            }
        }

        DisplacedRow? releasedRow = null;
        if (needReinstate)
        {
            var captured = await OpLogApplier.CaptureUniqueValuesAsync(conn, tx, compiled.Schema, id, cancellationToken).ConfigureAwait(false);
            switch (captured)
            {
                case DisplacedRow row:
                    releasedRow = row;
                    break;
                case StorageFailure f:
                    return f;
            }
        }

        IReadOnlyDictionary<string, string>? deletedRefs = null;
        if (compiled.HasRefFields)
        {
            var refsOutcome = await ReadDeletedRefsAsync(conn, tx, compiled.Schema, liveRowid, cancellationToken).ConfigureAwait(false);
            switch (refsOutcome)
            {
                case DeletedRefs found:
                    deletedRefs = found.Values;
                    break;
                case StorageFailure f:
                    return f;
            }
        }

        var cascadeOutcome = await OpLogApplier.CleanCascadedChildrenAsync(conn, tx, catalog, compiled, id, deleteHlc, nodeId, cancellationToken).ConfigureAwait(false);
        if (MapDeleteFailure(cascadeOutcome) is { } cascadeFailure)
        {
            return cascadeFailure;
        }

        if (compiled.HasSearchableFields && ExecuteFtsDeleteRaw(db, compiled, liveRowid) is { } ftsErr)
        {
            return MapDeleteError(ftsErr);
        }

        if (ExecuteDeleteByIdRaw(db, compiled, id, out _) is { } deleteErr)
        {
            return MapDeleteError(deleteErr);
        }

        if (releasedRow is { Groups.Count: > 0 } previous)
        {
            var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
            var reinstated = await OpLogApplier.ReinstateReleasedAsync(conn, tx, catalog.Schemas, compiled.Schema, previous, id, now, cancellationToken).ConfigureAwait(false);
            if (reinstated is StorageFailure reinstateFailure)
            {
                return reinstateFailure;
            }
        }

        return new DocumentDeleted(compiled.Schema.Name, id) { Refs = deletedRefs };
    }

    private static void BindPreparedColumns(sqlite3_stmt stmt, CompiledCollection compiled, PreparedDocument prepared, int startIndex)
    {
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            raw.sqlite3_bind_text(stmt, startIndex, prepared.FullDataJson);
            return;
        }

        var fieldCount = schema.Fields.Count;
        var colValues = prepared.ColumnValues;
        for (var i = 0; i < fieldCount; i++)
        {
            var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(schema.Fields[i].Name);
            SqliteRaw.BindValue(stmt, startIndex + i, val);
        }

        if (schema.Mode == CollectionMode.Hybrid)
        {
            raw.sqlite3_bind_text(stmt, startIndex + fieldCount, prepared.ExtraJson);
        }
    }

    private static DeleteDocumentOutcome? MapDeleteFailure(SqliteWriteOutcome outcome) =>
        outcome is int ? null : MapDeleteError(outcome);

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
