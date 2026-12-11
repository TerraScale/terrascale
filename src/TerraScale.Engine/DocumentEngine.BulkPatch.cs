using System.Buffers;
using System.Diagnostics;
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
    private readonly record struct BulkFtsChange(long Rowid, string Id, string NewSearchText);

    private readonly record struct PatchedColumn(string Name, string QuotedColumn, object? SqlValue, JsonElement Element, bool Searchable);

    private sealed record CompiledBulkPatch(
        List<PatchedColumn> TypedColumns,
        Dictionary<string, JsonElement> ExtraSets,
        HashSet<string> ExtraUnsets,
        bool TouchesSearchable,
        bool TouchesExtras);

    private readonly union CompileBulkPatchOutcome(CompiledBulkPatch, EngineValidationFailure);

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

    internal static void WriteRawFieldValue(Utf8JsonWriter writer, FieldType type, sqlite3_stmt stmt, int ordinal)
    {
        if (type is FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json)
        {
            var span = raw.sqlite3_column_blob(stmt, ordinal);
            if (span.IsEmpty && raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL)
            {
                writer.WriteNullValue();
                return;
            }

            if (type == FieldType.Json)
            {
                WriteRawJsonOrString(writer, span);
            }
            else
            {
                writer.WriteStringValue(span);
            }
            return;
        }

        if (raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL)
        {
            writer.WriteNullValue();
            return;
        }

        switch (type)
        {
            case FieldType.Whole:
                writer.WriteNumberValue(raw.sqlite3_column_int64(stmt, ordinal));
                break;
            case FieldType.Real:
                writer.WriteNumberValue(raw.sqlite3_column_double(stmt, ordinal));
                break;
            case FieldType.Bool:
                writer.WriteBooleanValue(raw.sqlite3_column_int64(stmt, ordinal) != 0);
                break;
            default:
                throw new UnreachableException();
        }
    }

    internal static void WriteRawJsonOrString(Utf8JsonWriter writer, ReadOnlySpan<byte> utf8)
    {
        try
        {
            writer.WriteRawValue(utf8, skipInputValidation: false);
        }
        catch (JsonException)
        {
            writer.WriteStringValue(utf8);
        }
    }

    internal static void WriteRawExtraProperties(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> utf8,
        Dictionary<string, FieldDefinition>? excludeFields,
        HashSet<string>? whitelist)
    {
        if (DocumentCodec.IsEmptyJsonObject(utf8))
        {
            return;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return;
            }

            var remaining = whitelist?.Count ?? int.MaxValue;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var name = reader.GetString();
                if (!reader.Read())
                {
                    break;
                }

                var skip = name is null
                    || (excludeFields is not null && excludeFields.ContainsKey(name))
                    || (whitelist is not null && !whitelist.Contains(name));

                if (skip)
                {
                    reader.Skip();
                    continue;
                }

                writer.WritePropertyName(name!);
                var valueStart = (int)reader.TokenStartIndex;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }

                var valueEnd = (int)reader.BytesConsumed;
                writer.WriteRawValue(utf8.Slice(valueStart, valueEnd - valueStart), skipInputValidation: true);

                if (whitelist is not null && --remaining == 0)
                {
                    break;
                }
            }
        }
        catch (JsonException)
        {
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
            if (!field.Searchable)
            {
                continue;
            }

            if (patchedByIndex is not null && patchedByIndex[i] is { } patched)
            {
                DocumentCodec.AppendSearchValue(sb, patched.Element, includeScalars: true);
                continue;
            }

            var ordinal = 3 + i;
            if (raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL)
            {
                continue;
            }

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
                    try
                    {
                        var elem = EngineJson.ParseStandalone(rawUtf8);
                        DocumentCodec.AppendSearchValue(sb, elem, includeScalars: true);
                    }
                    catch (JsonException)
                    {
                        DocumentCodec.AppendToken(sb, Encoding.UTF8.GetString(rawUtf8));
                    }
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

    private static CompileBulkPatchOutcome CompileBulkPatch(CompiledCollection compiled, JsonElement patch)
    {
        if (!DocumentCodec.AllNumbersFinite(patch, 0))
        {
            return new EngineValidationFailure("Document payload contains a non-finite number.");
        }

        var schema = compiled.Schema;
        var detachedPatch = patch.Clone();
        var typedByName = new Dictionary<string, PatchedColumn>(StringComparer.Ordinal);
        var extraSets = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var extraUnsets = new HashSet<string>(StringComparer.Ordinal);
        List<string>? unsetKeys = null;

        foreach (var prop in detachedPatch.EnumerateObject())
        {
            if (prop.Name == "id")
            {
                if (prop.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    return new EngineValidationFailure("Document field 'id' must be a string.");
                }
                continue;
            }
            if (prop.Name is "createdAt" or "updatedAt")
            {
                continue;
            }
            if (prop.Name == DocumentCodec.UnsetKey)
            {
                var unset = DocumentCodec.ReadUnset(prop.Value);
                if (unset.Error is { } err)
                {
                    return new EngineValidationFailure(err.Message);
                }
                unsetKeys = unset.Keys;
                continue;
            }

            if (compiled.FieldMap.TryGetValue(prop.Name, out var fieldDef))
            {
                var normalized = EngineJson.NormalizeDetached(prop.Value);
                var coerced = DocumentCodec.CoerceField(fieldDef, normalized);
                switch (coerced)
                {
                    case DocumentCodec.CoercedValue ok:
                        var element = ok.Value is null
                            ? EngineJson.NullElement
                            : fieldDef.Type == FieldType.Bool
                                ? (ok.Value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement)
                                : fieldDef.Type == FieldType.DateTime && ok.Value is string norm
                                    ? EngineJson.ToElement(norm)
                                    : normalized;
                        typedByName[fieldDef.Name] = new PatchedColumn(
                            fieldDef.Name,
                            Identifiers.Quote(Identifiers.FieldColumn(fieldDef.Name)),
                            ok.Value,
                            element,
                            fieldDef.Searchable);
                        break;
                    case DocumentValidationError err:
                        return new EngineValidationFailure(err.Message);
                }
            }
            else if (schema.Mode == CollectionMode.Schema)
            {
                return new EngineValidationFailure($"Unknown field '{prop.Name}' on strict Schema collection '{schema.Name}'.");
            }
            else
            {
                extraSets[prop.Name] = EngineJson.NormalizeDetached(prop.Value);
            }
        }

        if (unsetKeys is not null)
        {
            for (var i = 0; i < unsetKeys.Count; i++)
            {
                var key = unsetKeys[i];
                if (compiled.FieldMap.TryGetValue(key, out var fieldDef))
                {
                    if (fieldDef.Required)
                    {
                        return new EngineValidationFailure($"Required field '{key}' cannot be unset.");
                    }

                    typedByName[fieldDef.Name] = new PatchedColumn(
                        fieldDef.Name,
                        Identifiers.Quote(Identifiers.FieldColumn(fieldDef.Name)),
                        null,
                        EngineJson.NullElement,
                        fieldDef.Searchable);
                }
                else if (schema.Mode == CollectionMode.Schema)
                {
                    return new EngineValidationFailure($"Unknown field '{key}' on strict Schema collection '{schema.Name}'.");
                }
                else
                {
                    extraSets.Remove(key);
                    extraUnsets.Add(key);
                }
            }
        }

        var typedList = new List<PatchedColumn>(typedByName.Count);
        var touchesSearchable = schema.Mode == CollectionMode.Hybrid && (extraSets.Count > 0 || extraUnsets.Count > 0);
        foreach (var col in typedByName.Values)
        {
            typedList.Add(col);
            if (col.Searchable)
            {
                touchesSearchable = true;
            }
        }

        var touchesExtras = schema.Mode == CollectionMode.Hybrid && (extraSets.Count > 0 || extraUnsets.Count > 0);
        return new CompiledBulkPatch(typedList, extraSets, extraUnsets, touchesSearchable, touchesExtras);
    }

    private static BulkWriteOutcome MapBulkWriteError(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new StorageFailure("Unexpected write outcome."),
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private BulkApplied RunBulkTypedUpdateFastJson(
        SqliteConnection conn,
        CompiledCollection compiled,
        CompiledWhere clause,
        IReadOnlyList<string> candidates,
        CompiledBulkPatch compiledPatch,
        CancellationToken cancellationToken)
    {
        var schema = compiled.Schema;
        var fields = schema.Fields;
        var fieldCount = fields.Count;
        var isHybrid = schema.Mode == CollectionMode.Hybrid;
        var patchedByIndex = new PatchedColumn?[fieldCount];
        for (var c = 0; c < compiledPatch.TypedColumns.Count; c++)
        {
            var col = compiledPatch.TypedColumns[c];
            if (compiled.FieldIndexMap.TryGetValue(col.Name, out var fIdx))
            {
                patchedByIndex[fIdx] = col;
            }
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var sb = new StringBuilder(256);
        sb.Append("SELECT t0.id, t0.rowid, json_object('id', t0.id, 'createdAt', t0._created_at, 'updatedAt', @_now, 'data', ");
        if (fieldCount == 0)
        {
            sb.Append("json('{}')");
        }
        else
        {
            sb.Append("json_object(");
            for (var c = 0; c < fieldCount; c++)
            {
                if (c > 0)
                {
                    sb.Append(", ");
                }

                var field = fields[c];
                sb.Append('\'').Append(field.Name).Append("', ");
                if (patchedByIndex[c] is not null)
                {
                    sb.Append("json(@_bp").Append(c).Append(')');
                }
                else
                {
                    CompiledCollection.AppendFieldJsonExpr(sb, field.Type, compiled.QuotedFieldColumns[c]);
                }
            }
            sb.Append(')');
        }
        sb.Append(')');
        if (isHybrid)
        {
            sb.Append(", CASE WHEN t0._extra = '{}' THEN NULL ELSE t0._extra END");
        }
        sb.Append(" FROM ").Append(compiled.QuotedTable).Append(" t0 WHERE t0.id IN (SELECT value FROM json_each(@bulkIds)) AND (").Append(clause.Sql).Append(") ORDER BY t0.id ASC LIMIT @bulkLimit;");

        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.RentStatement(db, sb.ToString(), out var selectLease) is { } selectPrepErr)
        {
            return new BulkApplied(MapBulkWriteError(selectPrepErr), []);
        }

        var written = new List<string>(128);
        var rowids = new List<long>(128);
        var pending = new List<PendingOp>(128);
        ArrayBufferWriter<byte>? extraBuf = null;
        Utf8JsonWriter? extraWriter = null;
        var healthy = false;

        try
        {
            var selectStmt = selectLease.Stmt!;
            SqliteRaw.BindNamedParameters(selectStmt, clause.Parameters);
            var idsIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@bulkIds");
            if (idsIdx > 0)
            {
                raw.sqlite3_bind_text(selectStmt, idsIdx, JsonSerializer.Serialize(candidates, EngineJson.Options));
            }
            var nowIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@_now");
            if (nowIdx > 0)
            {
                raw.sqlite3_bind_text(selectStmt, nowIdx, now);
            }
            var limitIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@bulkLimit");
            if (limitIdx > 0)
            {
                raw.sqlite3_bind_int64(selectStmt, limitIdx, MaxBulkDocuments + 1);
            }
            for (var c = 0; c < fieldCount; c++)
            {
                if (patchedByIndex[c] is { } patchedCol)
                {
                    var pIdx = raw.sqlite3_bind_parameter_index(selectStmt, $"@_bp{c}");
                    if (pIdx > 0)
                    {
                        raw.sqlite3_bind_text(selectStmt, pIdx, patchedCol.Element.GetRawText());
                    }
                }
            }

            int rc;
            while ((rc = raw.sqlite3_step(selectStmt)) == raw.SQLITE_ROW)
            {
                if (written.Count >= MaxBulkDocuments)
                {
                    healthy = true;
                    return new BulkApplied(new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."), []);
                }

                var id = Encoding.UTF8.GetString(raw.sqlite3_column_blob(selectStmt, 0));
                var rowid = raw.sqlite3_column_int64(selectStmt, 1);
                var docSpan = raw.sqlite3_column_blob(selectStmt, 2);
                var extraSpan = isHybrid ? raw.sqlite3_column_blob(selectStmt, 3) : default;

                var snapshotJson = extraSpan.IsEmpty
                    ? Encoding.UTF8.GetString(docSpan)
                    : SpliceSnapshotExtra(docSpan, extraSpan, compiled.FieldMap, fieldCount > 0, ref extraBuf, ref extraWriter);

                if (docSpan.Length + extraSpan.Length > _maxDocumentBytes
                    && EngineJson.ParseDocumentSnapshot(snapshotJson) is DocumentSnapshotPayload parsedPayload)
                {
                    var measured = EngineJson.SerializeDocumentSnapshot(parsedPayload);
                    var bytes = measured.DataBytes > _maxDocumentBytes ? EngineJson.DocumentValueBytes(parsedPayload, measured) : measured.DataBytes;
                    if (bytes > _maxDocumentBytes)
                    {
                        healthy = true;
                        return new BulkApplied(new EngineValidationFailure($"Document '{id}': Document is {bytes} bytes; the maximum is {_maxDocumentBytes} bytes."), []);
                    }
                }

                written.Add(id);
                rowids.Add(rowid);
                pending.Add(new PendingOp(OpLogKinds.DocumentUpdate, schema.Name, id, snapshotJson));
            }

            if (rc != raw.SQLITE_DONE)
            {
                return new BulkApplied(MapBulkWriteError(SqliteRaw.MapError(db, rc)), []);
            }

            healthy = true;
        }
        finally
        {
            extraWriter?.Dispose();
            if (extraBuf is not null)
            {
                EngineJson.ReleaseBuffer(extraBuf);
            }
            selectLease.Return(healthy);
        }

        if (written.Count == 0)
        {
            return new BulkApplied(new BulkWriteResponse(0, 0, []), []);
        }

        var batchErr = ExecuteBulkUpdateSetBased(db, compiled, compiledPatch, now, rowids, cancellationToken);
        if (batchErr is { } failed)
        {
            return new BulkApplied(MapBulkWriteError(failed), []);
        }

        return new BulkApplied(new BulkWriteResponse(written.Count, written.Count, written), pending);
    }

    private static string SpliceSnapshotExtra(
        ReadOnlySpan<byte> docSpan,
        ReadOnlySpan<byte> extraSpan,
        Dictionary<string, FieldDefinition> fieldMap,
        bool hasTypedFields,
        ref ArrayBufferWriter<byte>? extraBuf,
        ref Utf8JsonWriter? extraWriter)
    {
        if (extraBuf is null)
        {
            extraBuf = EngineJson.AcquireBuffer();
            extraWriter = new Utf8JsonWriter(extraBuf, EngineJson.FastWriterOptions);
        }
        else
        {
            extraBuf.ResetWrittenCount();
            extraWriter!.Reset(extraBuf);
        }

        extraWriter.WriteStartObject();
        WriteRawExtraProperties(extraWriter, extraSpan, fieldMap, whitelist: null);
        extraWriter.WriteEndObject();
        extraWriter.Flush();

        var extraObj = extraBuf.WrittenSpan;
        if (extraObj.Length <= 2 || docSpan.Length < 2)
        {
            return Encoding.UTF8.GetString(docSpan);
        }

        var inner = extraObj[1..^1];
        var head = docSpan[..^2];
        var totalLen = head.Length + (hasTypedFields ? 1 : 0) + inner.Length + 2;
        byte[]? rented = null;
        Span<byte> combined = totalLen <= 2048
            ? stackalloc byte[totalLen]
            : (rented = ArrayPool<byte>.Shared.Rent(totalLen));
        try
        {
            var pos = 0;
            head.CopyTo(combined);
            pos += head.Length;
            if (hasTypedFields)
            {
                combined[pos++] = (byte)',';
            }
            inner.CopyTo(combined[pos..]);
            pos += inner.Length;
            combined[pos++] = (byte)'}';
            combined[pos++] = (byte)'}';
            return Encoding.UTF8.GetString(combined[..pos]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
