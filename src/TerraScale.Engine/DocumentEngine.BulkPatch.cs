using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct PatchedColumn(string Name, string QuotedColumn, object? SqlValue, JsonElement Element, bool Searchable);
    internal readonly record struct FastPatchCol(int FieldIndex, TypedSqlValue Value);

    [InlineArray(8)]
    internal struct FastPatchCols { private FastPatchCol _element0; }

    internal struct FastTypedPatch
    {
        public FastPatchCols Columns;
        public int Count;
        public JsonElement SourcePayload;
        public bool HasSourcePayload;
        internal ReadOnlyMemory<byte> SourceUtf8;
        internal ReadOnlySpan<byte> GetSourceUtf8Span() => !SourceUtf8.IsEmpty ? SourceUtf8.Span : (HasSourcePayload ? JsonMarshal.GetRawUtf8Value(SourcePayload) : default);
    }

    private sealed record CompiledBulkPatch(List<PatchedColumn> TypedColumns, Dictionary<string, JsonElement> ExtraSets, HashSet<string> ExtraUnsets, bool TouchesSearchable, bool TouchesExtras);
    private readonly union CompileBulkPatchOutcome(CompiledBulkPatch, EngineValidationFailure);

    private sealed class DirectUpdatePlan(string sql, int[] fieldToRetCol, int extraRetCol)
    { public readonly string Sql = sql; public readonly int[] FieldToRetCol = fieldToRetCol; public readonly int ExtraRetCol = extraRetCol; }

    private const int MaxCachedDirectUpdateSql = 256;
    private static readonly ConditionalWeakTable<CompiledCollection, ConcurrentDictionary<ulong, DirectUpdatePlan>> DirectUpdatePlanByCollection = new();
    private static readonly ConcurrentDictionary<string, DirectUpdatePlan> DirectUpdatePlanFallback = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> DirectUpdateSqlFallback = new(StringComparer.Ordinal);

    internal static void WriteRawFieldValue(Utf8JsonWriter writer, FieldType type, sqlite3_stmt stmt, int ordinal, bool singleLine = false)
    {
        if (type is FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json)
        {
            var span = type == FieldType.Json ? DocumentCodec.DecodeColJson(stmt, 0, ordinal, out _) : raw.sqlite3_column_blob(stmt, ordinal);
            if (span.IsEmpty && raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL) { writer.WriteNullValue(); return; }
            if (type == FieldType.Json && singleLine && span.IndexOfAny((byte)'\r', (byte)'\n') >= 0) { WriteSingleLineJson(writer, span); }
            else if (type == FieldType.Json) { WriteRawJsonOrString(writer, span); }
            else { writer.WriteStringValue(span); }
            return;
        }

        if (raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL) { writer.WriteNullValue(); return; }

        switch (type)
        {
            case FieldType.Whole: writer.WriteNumberValue(raw.sqlite3_column_int64(stmt, ordinal)); break;
            case FieldType.Real: writer.WriteNumberValue(raw.sqlite3_column_double(stmt, ordinal)); break;
            case FieldType.Bool: writer.WriteBooleanValue(raw.sqlite3_column_int64(stmt, ordinal) != 0); break;
            default: throw new UnreachableException();
        }
    }

    internal static void WriteRawJsonOrString(Utf8JsonWriter writer, ReadOnlySpan<byte> utf8)
    { var decoded = DocumentCodec.DecodeSpanIfEncoded(utf8, out _); try { writer.WriteRawValue(decoded, skipInputValidation: false); } catch (JsonException) { writer.WriteStringValue(decoded); } }

    internal static void WriteRawExtraProperties(
        Utf8JsonWriter writer, ReadOnlySpan<byte> utf8,
        Dictionary<string, FieldDefinition>? excludeFields, HashSet<string>? whitelist, bool singleLine = false)
    {
        utf8 = DocumentCodec.DecodeSpanIfEncoded(utf8, out _);
        if (DocumentCodec.IsEmptyJsonObject(utf8)) { return; }

        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return; }

            var remaining = whitelist?.Count ?? int.MaxValue;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { break; }
                if (reader.TokenType != JsonTokenType.PropertyName) { continue; }

                var name = reader.GetString();
                if (!reader.Read()) { break; }

                var skip = name is null || (excludeFields is not null && excludeFields.ContainsKey(name)) || (whitelist is not null && !whitelist.Contains(name));
                if (skip) { reader.Skip(); continue; }
                writer.WritePropertyName(name!);
                var valueStart = (int)reader.TokenStartIndex;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) { reader.Skip(); }
                var value = utf8.Slice(valueStart, (int)reader.BytesConsumed - valueStart);
                if (singleLine && value.IndexOfAny((byte)'\r', (byte)'\n') >= 0) { WriteSingleLineJson(writer, value); }
                else { writer.WriteRawValue(value, skipInputValidation: true); }
                if (whitelist is not null && --remaining == 0) { break; }
            }
        }
        catch (JsonException) { }
    }

    private static CompileBulkPatchOutcome CompileBulkPatch(CompiledCollection compiled, JsonElement patch)
    {
        if (!DocumentCodec.AllNumbersFinite(patch, 0)) { return new EngineValidationFailure("Document payload contains a non-finite number."); }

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
                if (prop.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) { return new EngineValidationFailure("Document field 'id' must be a string."); }
                continue;
            }
            if (prop.Name is "createdAt" or "updatedAt") { continue; }
            if (prop.Name == DocumentCodec.UnsetKey)
            {
                var unset = DocumentCodec.ReadUnset(prop.Value);
                if (unset.Error is { } err) { return new EngineValidationFailure(err.Message); }
                unsetKeys = unset.Keys;
                continue;
            }

            if (compiled.FieldMap.TryGetValue(prop.Name, out var fieldDef))
            {
                var normalized = EngineJson.NormalizeDetached(prop.Value);
                switch (DocumentCodec.CoerceField(fieldDef, normalized))
                {
                    case DocumentCodec.CoercedValue ok:
                        var element = ok.Value is null
                            ? EngineJson.NullElement
                            : fieldDef.Type == FieldType.Bool
                                ? (ok.Value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement)
                                : fieldDef.Type == FieldType.DateTime && ok.Value is string norm
                                    ? EngineJson.ToElement(norm)
                                    : normalized;
                        typedByName[fieldDef.Name] = new PatchedColumn(fieldDef.Name, Identifiers.Quote(Identifiers.FieldColumn(fieldDef.Name)), ok.Value, element, fieldDef.Searchable);
                        break;
                    case DocumentValidationError err:
                        return new EngineValidationFailure(err.Message);
                }
            }
            else if (schema.Mode == CollectionMode.Schema) { return new EngineValidationFailure($"Unknown field '{prop.Name}' on strict Schema collection '{schema.Name}'."); }
            else { extraSets[prop.Name] = EngineJson.NormalizeDetached(prop.Value); }
        }

        if (unsetKeys is not null)
        {
            for (var i = 0; i < unsetKeys.Count; i++)
            {
                var key = unsetKeys[i];
                if (typedByName.ContainsKey(key) || extraSets.ContainsKey(key))
                {
                    return new EngineValidationFailure($"Field '{key}' cannot be both set and included in '$unset' in the same patch.");
                }

                if (compiled.FieldMap.TryGetValue(key, out var fieldDef))
                {
                    if (fieldDef.Required) { return new EngineValidationFailure($"Required field '{key}' cannot be unset."); }
                    typedByName[fieldDef.Name] = new PatchedColumn(fieldDef.Name, Identifiers.Quote(Identifiers.FieldColumn(fieldDef.Name)), null, EngineJson.NullElement, fieldDef.Searchable);
                }
                else if (schema.Mode == CollectionMode.Schema) { return new EngineValidationFailure($"Unknown field '{key}' on strict Schema collection '{schema.Name}'."); }
                else { extraSets.Remove(key); extraUnsets.Add(key); }
            }
        }

        var typedList = new List<PatchedColumn>(typedByName.Count);
        var touchesSearchable = compiled.IndexExtraForSearch && (extraSets.Count > 0 || extraUnsets.Count > 0);
        foreach (var col in typedByName.Values) { typedList.Add(col); if (col.Searchable) { touchesSearchable = true; } }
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
        sqlite3 db, RawHandleState? state, string databaseKey, CompiledCollection compiled,
        CompiledWhere clause, CompiledBulkPatch compiledPatch, out DateTimeOffset utcNow, CancellationToken cancellationToken)
    {
        var schema = compiled.Schema;
        var fields = schema.Fields;
        var fieldCount = fields.Count;
        var isHybrid = schema.Mode == CollectionMode.Hybrid;
        var patchedByIndex = new PatchedColumn?[fieldCount];
        for (var c = 0; c < compiledPatch.TypedColumns.Count; c++)
        {
            var col = compiledPatch.TypedColumns[c];
            if (compiled.FieldIndexMap.TryGetValue(col.Name, out var fIdx)) { patchedByIndex[fIdx] = col; }
        }

        utcNow = NextWriteTimestamp(databaseKey, db);
        var now = QueryCompiler.FormatTimestamp(utcNow);
        var sb = new StringBuilder(256);
        var nextUpdatedSql = QueryCompiler.NextUpdatedAtSql("@_now");
        sb.Append("SELECT t0.id, t0.rowid, json_object('id', t0.id, 'createdAt', t0._created_at, 'updatedAt', ").Append(nextUpdatedSql).Append(", 'data', ");
        if (fieldCount == 0) { sb.Append("json('{}')"); }
        else
        {
            sb.Append("json_object(");
            for (var c = 0; c < fieldCount; c++)
            {
                if (c > 0) { sb.Append(", "); }
                var field = fields[c];
                sb.Append('\'').Append(field.Name).Append("', ");
                if (patchedByIndex[c] is not null) { sb.Append("json(@_bp").Append(c).Append(')'); }
                else { CompactWriteHelpers.AppendSafeFieldJsonExpr(sb, field.Type, compiled.QuotedFieldColumns[c]); }
            }
            sb.Append(')');
        }
        sb.Append("), ").Append(nextUpdatedSql);
        if (isHybrid) { sb.Append(", CASE WHEN t0._extra = '{}' THEN NULL ELSE t0._extra END"); }
        sb.Append(" FROM ").Append(compiled.QuotedTable).Append(" t0 WHERE (").Append(clause.Sql).Append(") ORDER BY t0.id ASC LIMIT @bulkLimit;");

        if (SqliteRaw.Prepare(db, sb.ToString(), out var selectStmt) is { } selectPrepErr) { return new BulkApplied(MapBulkWriteError(selectPrepErr), []); }

        var written = new List<string>(64);
        var rowids = new List<long>(64);
        var pending = new List<PendingOp>(64);
        ArrayBufferWriter<byte>? extraBuf = null;
        Utf8JsonWriter? extraWriter = null;
        Span<byte> nowBuf = stackalloc byte[28];
        var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
        var maxUpdatedTicks = utcNow.UtcTicks;

        try
        {
            SqliteRaw.BindNamedParameters(selectStmt, clause.Parameters);
            var nowIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@_now");
            if (nowIdx > 0) { raw.sqlite3_bind_text(selectStmt, nowIdx, now); }
            var limitIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@bulkLimit");
            if (limitIdx > 0) { raw.sqlite3_bind_int64(selectStmt, limitIdx, MaxBulkDocuments + 1); }
            for (var c = 0; c < fieldCount; c++)
            {
                if (patchedByIndex[c] is { } patchedCol)
                {
                    var pIdx = raw.sqlite3_bind_parameter_index(selectStmt, $"@_bp{c}");
                    if (pIdx > 0) { raw.sqlite3_bind_text(selectStmt, pIdx, patchedCol.Element.GetRawText()); }
                }
            }

            int rc;
            while ((rc = raw.sqlite3_step(selectStmt)) == raw.SQLITE_ROW)
            {
                if (written.Count >= MaxBulkDocuments) { return new BulkApplied(new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."), []); }

                var id = Encoding.UTF8.GetString(raw.sqlite3_column_blob(selectStmt, 0));
                var rowid = raw.sqlite3_column_int64(selectStmt, 1);
                var docSpan = raw.sqlite3_column_blob(selectStmt, 2);
                var updatedSpan = raw.sqlite3_column_blob(selectStmt, 3);
                if (!updatedSpan.SequenceEqual(nowUtf8))
                {
                    var ticks = QueryCompiler.ParseTimestampUtf8(updatedSpan).UtcTicks;
                    if (ticks > maxUpdatedTicks) { maxUpdatedTicks = ticks; }
                }
                var extraSpan = isHybrid ? DocumentCodec.DecodeColJson(selectStmt, 0, 4, out _) : default;

                var snapshotJson = extraSpan.IsEmpty
                    ? Encoding.UTF8.GetString(docSpan)
                    : SpliceSnapshotExtra(docSpan, extraSpan, compiled.FieldMap, fieldCount > 0, ref extraBuf, ref extraWriter);

                if (docSpan.Length + extraSpan.Length > _maxDocumentBytes
                    && EngineJson.ParseDocumentSnapshot(snapshotJson) is DocumentSnapshotPayload parsedPayload)
                {
                    var measured = EngineJson.SerializeDocumentSnapshot(parsedPayload);
                    var bytes = measured.DataBytes > _maxDocumentBytes ? EngineJson.DocumentValueBytes(parsedPayload, measured) : measured.DataBytes;
                    if (bytes > _maxDocumentBytes) { return new BulkApplied(new EngineValidationFailure($"Document '{id}': Document is {bytes} bytes; the maximum is {_maxDocumentBytes} bytes."), []); }
                }

                written.Add(id);
                rowids.Add(rowid);
                pending.Add(new PendingOp(OpLogKinds.DocumentUpdate, schema.Name, id, snapshotJson));
            }

            if (rc != raw.SQLITE_DONE) { return new BulkApplied(MapBulkWriteError(SqliteRaw.MapError(db, rc)), []); }
        }
        finally
        {
            extraWriter?.Dispose();
            if (extraBuf is not null) { EngineJson.ReleaseBuffer(extraBuf); }
            selectStmt.Dispose();
        }

        if (written.Count == 0) { return new BulkApplied(new BulkWriteResponse(0, 0, []), []); }
        if (ExecuteBulkUpdateSetBased(db, databaseKey, compiled, compiledPatch, now, rowids, cancellationToken) is { } failed) { return new BulkApplied(MapBulkWriteError(failed), []); }
        if (maxUpdatedTicks > utcNow.UtcTicks) { ObserveWriteTimestamp(databaseKey, new DateTimeOffset(maxUpdatedTicks, TimeSpan.Zero)); }
        _ = state;
        return new BulkApplied(new BulkWriteResponse(written.Count, written.Count, written), pending);
    }

    private static string SpliceSnapshotExtra(
        ReadOnlySpan<byte> docSpan, ReadOnlySpan<byte> extraSpan, Dictionary<string, FieldDefinition> fieldMap,
        bool hasTypedFields, ref ArrayBufferWriter<byte>? extraBuf, ref Utf8JsonWriter? extraWriter)
    {
        if (extraBuf is null) { extraBuf = EngineJson.AcquireBuffer(); extraWriter = new Utf8JsonWriter(extraBuf, EngineJson.FastWriterOptions); }
        else { extraBuf.ResetWrittenCount(); extraWriter!.Reset(extraBuf); }

        extraWriter.WriteStartObject();
        WriteRawExtraProperties(extraWriter, extraSpan, fieldMap, whitelist: null);
        extraWriter.WriteEndObject();
        extraWriter.Flush();

        var extraObj = extraBuf.WrittenSpan;
        if (extraObj.Length <= 2 || docSpan.Length < 2) { return Encoding.UTF8.GetString(docSpan); }

        var inner = extraObj[1..^1];
        var head = docSpan[..^2];
        var totalLen = head.Length + (hasTypedFields ? 1 : 0) + inner.Length + 2;
        byte[]? rented = null;
        Span<byte> combined = totalLen <= 2048 ? stackalloc byte[totalLen] : (rented = ArrayPool<byte>.Shared.Rent(totalLen));
        try
        {
            var pos = 0;
            head.CopyTo(combined); pos += head.Length;
            if (hasTypedFields) { combined[pos++] = (byte)','; }
            inner.CopyTo(combined[pos..]); pos += inner.Length;
            combined[pos++] = (byte)'}'; combined[pos++] = (byte)'}';
            return Encoding.UTF8.GetString(combined[..pos]);
        }
        finally { if (rented is not null) { ArrayPool<byte>.Shared.Return(rented); } }
    }

    internal static bool TryCompileFastDirectPatchUtf8(CompiledCollection compiled, ReadOnlyMemory<byte> payloadUtf8, out FastTypedPatch patch)
    {
        var rawUtf8 = payloadUtf8.Span;
        if (compiled.Schema.Mode == CollectionMode.Schemaless || rawUtf8.IsEmpty) { patch = default; return false; }
        return TryCompileFastDirectPatchCore(compiled, rawUtf8, payloadUtf8, default, hasSourcePayload: false, out patch);
    }

    private static bool TryCompileFastDirectPatch(CompiledCollection compiled, JsonElement payload, out FastTypedPatch fastPatch)
    {
        if (compiled.Schema.Mode == CollectionMode.Schemaless || payload.ValueKind != JsonValueKind.Object) { fastPatch = default; return false; }
        return TryCompileFastDirectPatchCore(compiled, JsonMarshal.GetRawUtf8Value(payload), default, payload, hasSourcePayload: true, out fastPatch);
    }

    private static bool TryCompileFastDirectPatchCore(
        CompiledCollection compiled, ReadOnlySpan<byte> rawUtf8, ReadOnlyMemory<byte> sourceUtf8,
        JsonElement sourcePayload, bool hasSourcePayload, out FastTypedPatch fastPatch)
    {
        fastPatch = default;
        var fields = compiled.Schema.Fields;
        var hasSearchable = compiled.HasSearchableFields;
        var count = 0;

        try
        {
            var reader = new Utf8JsonReader(rawUtf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { break; }
                if (reader.TokenType != JsonTokenType.PropertyName || reader.ValueIsEscaped) { return false; }

                var nameSpan = reader.ValueSpan;
                if (!reader.Read()) { return false; }

                if (nameSpan.SequenceEqual("id"u8))
                {
                    if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null)) { return false; }
                    continue;
                }
                if (nameSpan.SequenceEqual("createdAt"u8) || nameSpan.SequenceEqual("updatedAt"u8))
                {
                    if (reader.TokenType is JsonTokenType.Number or JsonTokenType.StartObject or JsonTokenType.StartArray && !DocumentCodec.TrySkipAndValidateFinite(ref reader, 0)) { return false; }
                    continue;
                }
                if (!compiled.TryGetFieldIndexUtf8(nameSpan, out var fIdx)) { return false; }

                var fieldDef = fields[fIdx];
                if (fieldDef.Type == FieldType.Json || (fieldDef.Searchable && hasSearchable) || count == 8) { return false; }
                for (var j = 0; j < count; j++) { if (fastPatch.Columns[j].FieldIndex == fIdx) { return false; } }
                if (!DocumentCodec.TryCoerceTypedField(fieldDef, ref reader, rawUtf8, out var typedVal, out _)) { return false; }
                fastPatch.Columns[count++] = new FastPatchCol(fIdx, typedVal);
            }

            if (!hasSourcePayload && reader.Read()) { return false; }
        }
        catch (JsonException) { return false; }

        if (count == 0 || (!hasSourcePayload && rawUtf8.Contains((byte)'\\') && HasUnpairedSurrogateEscape(rawUtf8))) { return false; }
        fastPatch.Count = count;
        fastPatch.SourceUtf8 = sourceUtf8;
        fastPatch.SourcePayload = sourcePayload;
        fastPatch.HasSourcePayload = hasSourcePayload;
        return true;
    }

    private static DirectUpdatePlan GetOrBuildDirectUpdatePlan(CompiledCollection compiled, ref FastTypedPatch fastPatch)
    {
        ulong packed = 0;
        var canPack = true;
        for (var i = 0; i < fastPatch.Count; i++)
        {
            var fIdx = fastPatch.Columns[i].FieldIndex;
            if ((uint)fIdx >= 255u) { canPack = false; break; }
            packed = (packed << 8) | (uint)(fIdx + 1);
        }

        if (canPack)
        {
            var perCollection = DirectUpdatePlanByCollection.GetOrCreateValue(compiled);
            if (!perCollection.TryGetValue(packed, out var cached))
            {
                cached = BuildDirectUpdatePlan(compiled, ref fastPatch);
                if (perCollection.Count < MaxCachedDirectUpdateSql) { perCollection.TryAdd(packed, cached); }
            }
            return cached;
        }
        var keySb = new StringBuilder(compiled.QuotedTable.Length + compiled.ReturningColumns.Length + (fastPatch.Count * 16));
        keySb.Append(compiled.QuotedTable).Append('\0').Append(compiled.ReturningColumns);
        for (var i = 0; i < fastPatch.Count; i++) { keySb.Append('\0').Append(compiled.QuotedFieldColumns[fastPatch.Columns[i].FieldIndex]); }
        var key = keySb.ToString();
        if (DirectUpdatePlanFallback.TryGetValue(key, out var fallbackCached)) { return fallbackCached; }
        var fallbackBuilt = BuildDirectUpdatePlan(compiled, ref fastPatch);
        if (DirectUpdatePlanFallback.Count < MaxCachedDirectUpdateSql) { DirectUpdatePlanFallback.TryAdd(key, fallbackBuilt); }
        return fallbackBuilt;
    }

    private static DirectUpdatePlan BuildDirectUpdatePlan(CompiledCollection compiled, ref FastTypedPatch fastPatch, bool conditional = false)
    {
        var fieldCount = compiled.Schema.Fields.Count;
        var fieldToRetCol = new int[fieldCount];
        var sb = new StringBuilder(128);
        sb.Append("UPDATE ").Append(compiled.QuotedTable).Append(" SET _updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?2"));
        var paramOffset = conditional ? 4 : 3;
        for (var i = 0; i < fastPatch.Count; i++)
        {
            var fIdx = fastPatch.Columns[i].FieldIndex;
            fieldToRetCol[fIdx] = -(i + 1);
            sb.Append(", ").Append(compiled.QuotedFieldColumns[fIdx]).Append(" = ?").Append(i + paramOffset);
        }
        sb.Append(conditional ? " WHERE id = ?1 AND _updated_at = ?3 RETURNING _created_at, _updated_at" : " WHERE id = ?1 RETURNING _created_at, _updated_at");
        var nextCol = 2;
        for (var i = 0; i < fieldCount; i++) { if (fieldToRetCol[i] < 0) { continue; } fieldToRetCol[i] = nextCol++; sb.Append(", ").Append(compiled.QuotedFieldColumns[i]); }
        var extraRetCol = -1;
        if (compiled.Schema.Mode == CollectionMode.Hybrid) { extraRetCol = nextCol; sb.Append(", _extra"); }
        sb.Append(';');
        return new DirectUpdatePlan(sb.ToString(), fieldToRetCol, extraRetCol);
    }

    private static string GetOrBuildDirectUpdateSql(CompiledCollection compiled, CompiledBulkPatch compiledPatch)
    {
        var cols = compiledPatch.TypedColumns;
        var keySb = new StringBuilder(compiled.QuotedTable.Length + compiled.ReturningColumns.Length + (cols.Count * 16));
        keySb.Append(compiled.QuotedTable).Append('\0').Append(compiled.ReturningColumns);
        for (var i = 0; i < cols.Count; i++) { keySb.Append('\0').Append(cols[i].QuotedColumn); }
        var key = keySb.ToString();
        if (DirectUpdateSqlFallback.TryGetValue(key, out var cached)) { return cached; }

        var sb = new StringBuilder(128);
        sb.Append("UPDATE ").Append(compiled.QuotedTable).Append(" SET _updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?2"));
        for (var i = 0; i < cols.Count; i++) { sb.Append(", ").Append(cols[i].QuotedColumn).Append(" = ?").Append(i + 3); }
        sb.Append(" WHERE id = ?1 RETURNING ").Append(compiled.ReturningColumns).Append(';');
        var built = sb.ToString();
        if (DirectUpdateSqlFallback.Count < MaxCachedDirectUpdateSql) { DirectUpdateSqlFallback.TryAdd(key, built); }
        return built;
    }

    private static WriteDocumentOutcome ExecuteDirectPartialTypedUpdate(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, string id,
        ref FastTypedPatch fastPatch, string now, out string createdAtText, CancellationToken cancellationToken)
    {
        var utcNow = QueryCompiler.ParseTimestamp(now);
        Span<byte> nowBuf = stackalloc byte[64];
        scoped ReadOnlySpan<byte> nowUtf8;
        if (now.Length <= 64 && Ascii.IsValid(now))
        {
            Ascii.FromUtf16(now.AsSpan(), nowBuf, out var written);
            nowUtf8 = nowBuf[..written];
        }
        else { nowUtf8 = Encoding.UTF8.GetBytes(now); }

        var outcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, ref fastPatch, utcNow, nowUtf8, out _, out _, cancellationToken);
        createdAtText = outcome is StoredDocument doc ? QueryCompiler.FormatTimestamp(doc.CreatedAt) : string.Empty;
        return outcome;
    }

    private static WriteDocumentOutcome ExecuteDirectPartialTypedUpdate(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, string id,
        ref FastTypedPatch patch, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8,
        out byte[]? snapshotUtf8, out int dataBytes, CancellationToken cancellationToken)
    {
        snapshotUtf8 = null; dataBytes = 0;
        cancellationToken.ThrowIfCancellationRequested();
        var plan = GetOrBuildDirectUpdatePlan(compiled, ref patch);
        var rawUtf8 = patch.GetSourceUtf8Span();
        var useFastStep = state is { HasProgressHandler: false };
        StoredDocument? stored = null;

        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, plan.Sql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return MapWriteError(prepErr); }
            var healthy = false;
            try
            {
                if (BindAndStepDirectUpdate(db, stmt, pStmt, useFastStep, compiled, plan, ref patch, rawUtf8, id, utcNow, nowUtf8, out stored, out snapshotUtf8, out dataBytes) is { } err) { return err; }
                healthy = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
            }
            finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, plan.Sql); } }
            return stored is null ? new DocumentNotFound(compiled.Schema.Name, id) : stored;
        }

        if (SqliteRaw.RentStatement(db, state, plan.Sql, out var lease, skipClearBindings: true) is { } rentErr) { return MapWriteError(rentErr); }
        var rentHealthy = false; var wasReset = false; var added = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
            if (BindAndStepDirectUpdate(db, stmt, pStmt, useFastStep, compiled, plan, ref patch, rawUtf8, id, utcNow, nowUtf8, out stored, out snapshotUtf8, out dataBytes) is { } err) { return err; }
            if (pStmt != 0) { rentHealthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; wasReset = rentHealthy; }
            else { rentHealthy = true; }
        }
        finally
        {
            if (added) { lease.Stmt!.DangerousRelease(); }
            lease.Return(rentHealthy, alreadyReset: wasReset);
        }
        return stored is null ? new DocumentNotFound(compiled.Schema.Name, id) : stored;
    }

    private static unsafe WriteDocumentOutcome? BindAndStepDirectUpdate(
        sqlite3 db, sqlite3_stmt stmt, nint pStmt, bool useFastStep, CompiledCollection compiled, DirectUpdatePlan plan,
        ref FastTypedPatch patch, ReadOnlySpan<byte> rawUtf8, string id, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8,
        out StoredDocument? stored, out byte[]? snapshotUtf8, out int dataBytes)
    {
        stored = null; snapshotUtf8 = null; dataBytes = 0;
        if (pStmt != 0)
        {
            Span<byte> idBuf = stackalloc byte[128];
            fixed (byte* pRaw = rawUtf8)
            fixed (byte* pNow = nowUtf8)
            {
                _ = pRaw; _ = pNow;
                if (id.Length <= 128 && Ascii.FromUtf16(id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 1, idBuf[..idLen]); }
                else { NativeSqlite.BindText(pStmt, 1, id); }
                NativeSqlite.BindUtf8Static(pStmt, 2, nowUtf8);
                for (var i = 0; i < patch.Count; i++) { var tv = patch.Columns[i].Value; BindTypedValueNative(pStmt, i + 3, in tv, rawUtf8); }
                var rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                if (rc == raw.SQLITE_ROW)
                {
                    stored = ReadNarrowUpdatedRow(compiled, plan, ref patch, rawUtf8, id, utcNow, nowUtf8, stmt, pStmt, out snapshotUtf8, out dataBytes);
                    var doneRc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                    if (doneRc == raw.SQLITE_DONE) { return null; }
                    return MapWriteError(SqliteRaw.MapError(db, doneRc));
                }
                if (rc == raw.SQLITE_DONE) { return null; }
                return MapWriteError(SqliteRaw.MapError(db, rc));
            }
        }

        raw.sqlite3_bind_text(stmt, 1, id);
        SqliteRaw.BindUtf8(stmt, 2, nowUtf8);
        for (var i = 0; i < patch.Count; i++) { var tv = patch.Columns[i].Value; BindTypedValue(stmt, i + 3, in tv, rawUtf8); }
        var fallbackRc = raw.sqlite3_step(stmt);
        if (fallbackRc == raw.SQLITE_ROW)
        {
            stored = ReadNarrowUpdatedRow(compiled, plan, ref patch, rawUtf8, id, utcNow, nowUtf8, stmt, pStmt, out snapshotUtf8, out dataBytes);
            var doneRc = raw.sqlite3_step(stmt);
            if (doneRc == raw.SQLITE_DONE) { return null; }
            return MapWriteError(SqliteRaw.MapError(db, doneRc));
        }
        if (fallbackRc == raw.SQLITE_DONE) { return null; }
        return MapWriteError(SqliteRaw.MapError(db, fallbackRc));
    }

    private static StoredDocument ReadNarrowUpdatedRow(
        CompiledCollection compiled, DirectUpdatePlan plan, ref FastTypedPatch patch, ReadOnlySpan<byte> rawUtf8,
        string id, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8, sqlite3_stmt stmt, nint pStmt,
        out byte[]? snapshotUtf8, out int dataBytes)
    {
        var createdSpan = pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, 0) : raw.sqlite3_column_blob(stmt, 0);
        var createdAt = QueryCompiler.ParseTimestampUtf8(createdSpan);
        Span<byte> createdFallback = stackalloc byte[28];
        var createdUtf8 = createdSpan.Length == 28 && createdSpan[4] == (byte)'-' && createdSpan[10] == (byte)'T' && createdSpan[27] == (byte)'Z'
            ? createdSpan
            : createdFallback[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(createdAt, createdFallback)];
        var updatedSpan = pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, 1) : raw.sqlite3_column_blob(stmt, 1);
        var utcTs = updatedSpan.SequenceEqual(nowUtf8) ? utcNow.ToUniversalTime() : QueryCompiler.ParseTimestampUtf8(updatedSpan);

        Span<byte> idBuf = stackalloc byte[128];
        var idChars = id.AsSpan();
        var canWriteEnvelope = idChars.Length <= 128 && !idChars.ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars);
        scoped ReadOnlySpan<byte> idUtf8 = default;
        if (canWriteEnvelope)
        {
            if (!idChars.IsEmpty) { Ascii.FromUtf16(idChars, idBuf, out _); }
            idUtf8 = idBuf[..idChars.Length];
        }

        var specs = compiled.FieldReadSpecs;
        var map = plan.FieldToRetCol;
        var buffer = EngineJson.AcquireBuffer();
        try
        {
            int pos;
            int dataStart;
            Span<byte> dst;
            if (canWriteEnvelope)
            {
                var prefixLen = EngineJson.SnapshotEnvelopePrefixOverhead + idUtf8.Length + createdUtf8.Length + updatedSpan.Length;
                dst = buffer.GetSpan(Math.Max(prefixLen + 512, 512));
                pos = EngineJson.WriteSnapshotEnvelopePrefix(dst, idUtf8, createdUtf8, updatedSpan);
                dataStart = pos; dst[pos++] = (byte)'{';
            }
            else { dst = buffer.GetSpan(512); dst[0] = (byte)'{'; pos = 1; dataStart = 0; }

            for (var i = 0; i < specs.Length; i++)
            {
                ref readonly var spec = ref specs[i];
                var prefix = spec.KeyPrefixUtf8;
                var retCol = map[i];
                var fType = spec.Type;
                if (retCol < 0)
                {
                    var tv = patch.Columns[-retCol - 1].Value;
                    if (tv.Kind == TypedSqlValue.KindNull) { WriteRawLiteral(buffer, ref dst, ref pos, prefix, "null"u8); continue; }
                    if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref)
                    {
                        if (tv.Kind == TypedSqlValue.KindUtf8Slice) { WriteRawUtf8String(buffer, ref dst, ref pos, prefix, rawUtf8.Slice(tv.RawStart, tv.RawLength)); }
                        else { WriteRawManagedString(buffer, ref dst, ref pos, prefix, tv.TextValue!); }
                    }
                    else if (fType == FieldType.Whole) { WriteRawInt64(buffer, ref dst, ref pos, prefix, tv.IntValue); }
                    else if (fType == FieldType.Bool) { WriteRawLiteral(buffer, ref dst, ref pos, prefix, tv.IntValue != 0 ? "true"u8 : "false"u8); }
                    else if (fType == FieldType.Real) { WriteRawDouble(buffer, ref dst, ref pos, prefix, tv.DoubleValue); }
                    else { throw new UnreachableException(); }
                    continue;
                }
                if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json)
                {
                    var span = fType == FieldType.Json ? DocumentCodec.DecodeColJson(stmt, pStmt, retCol, out _) : (pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, retCol) : raw.sqlite3_column_blob(stmt, retCol));
                    if (span.IsEmpty && !spec.Required && (pStmt != 0 ? NativeSqlite.ColumnType(pStmt, retCol) : raw.sqlite3_column_type(stmt, retCol)) == raw.SQLITE_NULL) { WriteRawLiteral(buffer, ref dst, ref pos, prefix, "null"u8); continue; }
                    if (fType != FieldType.Json) { WriteRawUtf8String(buffer, ref dst, ref pos, prefix, span); continue; }
                    FlushPrefix(buffer, ref dst, ref pos, prefix);
                    var w = EngineJson.AcquireFastWriter(buffer);
                    try { WriteRawJsonOrString(w, span); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); }
                    dst = buffer.GetSpan(512);
                    continue;
                }
                if (!spec.Required && (pStmt != 0 ? NativeSqlite.ColumnType(pStmt, retCol) : raw.sqlite3_column_type(stmt, retCol)) == raw.SQLITE_NULL) { WriteRawLiteral(buffer, ref dst, ref pos, prefix, "null"u8); continue; }
                if (fType == FieldType.Whole) { WriteRawInt64(buffer, ref dst, ref pos, prefix, pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, retCol) : raw.sqlite3_column_int64(stmt, retCol)); }
                else if (fType == FieldType.Bool) { WriteRawLiteral(buffer, ref dst, ref pos, prefix, (pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, retCol) : raw.sqlite3_column_int64(stmt, retCol)) != 0 ? "true"u8 : "false"u8); }
                else if (fType == FieldType.Real) { WriteRawDouble(buffer, ref dst, ref pos, prefix, pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, retCol) : raw.sqlite3_column_double(stmt, retCol)); }
                else { throw new UnreachableException(); }
            }

            if (plan.ExtraRetCol >= 0)
            {
                var extraSpan = DocumentCodec.DecodeColJson(stmt, pStmt, plan.ExtraRetCol, out _);
                if (!DocumentCodec.IsEmptyJsonObject(extraSpan))
                {
                    EnsureSpan(buffer, ref dst, ref pos, 1);
                    dst[pos++] = (byte)'}';
                    buffer.Advance(pos);
                    var merged = new Dictionary<string, JsonElement>(specs.Length + 2, StringComparer.Ordinal);
                    foreach (var prop in EngineJson.ParseStandalone(buffer.WrittenSpan.Slice(dataStart)).EnumerateObject()) { merged[prop.Name] = EngineJson.NormalizeDetached(prop.Value); }
                    DocumentCodec.MergeJsonObjectUtf8(extraSpan, merged, overwrite: false);
                    snapshotUtf8 = null;
                    dataBytes = 0;
                    return new StoredDocument(id, createdAt, utcTs, merged);
                }
            }

            if (canWriteEnvelope)
            {
                EnsureSpan(buffer, ref dst, ref pos, 2);
                dst[pos++] = (byte)'}';
                var dataLen = buffer.WrittenCount + pos - dataStart;
                dst[pos++] = (byte)'}';
                buffer.Advance(pos);
                snapshotUtf8 = buffer.WrittenSpan.ToArray(); dataBytes = dataLen;
                return new StoredDocument(id, createdAt, utcTs, new RawJsonDocumentData(snapshotUtf8, dataStart, dataLen));
            }
            EnsureSpan(buffer, ref dst, ref pos, 1); dst[pos++] = (byte)'}'; buffer.Advance(pos);
            snapshotUtf8 = null; dataBytes = 0;
            return new StoredDocument(id, createdAt, utcTs, new RawJsonDocumentData(buffer.WrittenSpan.ToArray()));
        }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureSpan(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, int needed)
    {
        if (dst.Length - pos >= needed) { return; }
        if (pos > 0) { buffer.Advance(pos); pos = 0; }
        dst = buffer.GetSpan(Math.Max(needed, 512));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRawLiteral(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, ReadOnlySpan<byte> lit)
    { EnsureSpan(buffer, ref dst, ref pos, prefix.Length + lit.Length); prefix.CopyTo(dst.Slice(pos)); pos += prefix.Length; lit.CopyTo(dst.Slice(pos)); pos += lit.Length; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRawInt64(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, long val)
    {
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 21);
        prefix.CopyTo(dst.Slice(pos)); pos += prefix.Length;
        if (!Utf8Formatter.TryFormat(val, dst.Slice(pos), out var written)) { throw new UnreachableException(); }
        pos += written;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRawDouble(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, double val)
    {
        EnsureSpan(buffer, ref dst, ref pos, prefix.Length + 32);
        prefix.CopyTo(dst.Slice(pos)); pos += prefix.Length;
        if (double.IsFinite(val) && Utf8Formatter.TryFormat(val, dst.Slice(pos), out var written)) { pos += written; return; }
        buffer.Advance(pos); pos = 0;
        var w = EngineJson.AcquireFastWriter(buffer);
        try { w.WriteNumberValue(val); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); }
        dst = buffer.GetSpan(512);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRawUtf8String(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, ReadOnlySpan<byte> span)
    {
        if (!span.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes))
        {
            EnsureSpan(buffer, ref dst, ref pos, prefix.Length + span.Length + 2);
            prefix.CopyTo(dst.Slice(pos)); pos += prefix.Length;
            dst[pos++] = (byte)'"'; span.CopyTo(dst.Slice(pos)); pos += span.Length; dst[pos++] = (byte)'"';
            return;
        }
        FlushPrefix(buffer, ref dst, ref pos, prefix);
        var w = EngineJson.AcquireFastWriter(buffer);
        try { w.WriteStringValue(span); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); }
        dst = buffer.GetSpan(512);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRawManagedString(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix, string text)
    {
        var chars = text.AsSpan();
        if (!chars.ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars))
        {
            EnsureSpan(buffer, ref dst, ref pos, prefix.Length + chars.Length + 2);
            prefix.CopyTo(dst.Slice(pos)); pos += prefix.Length; dst[pos++] = (byte)'"';
            if (!chars.IsEmpty) { Ascii.FromUtf16(chars, dst.Slice(pos, chars.Length), out _); pos += chars.Length; }
            dst[pos++] = (byte)'"'; return;
        }
        FlushPrefix(buffer, ref dst, ref pos, prefix);
        var w = EngineJson.AcquireFastWriter(buffer);
        try { w.WriteStringValue(text); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); }
        dst = buffer.GetSpan(512);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FlushPrefix(ArrayBufferWriter<byte> buffer, ref Span<byte> dst, ref int pos, byte[] prefix)
    { EnsureSpan(buffer, ref dst, ref pos, prefix.Length); prefix.CopyTo(dst.Slice(pos)); buffer.Advance(pos + prefix.Length); pos = 0; }

    private WriteDocumentOutcome ExecuteDirectPartialTypedUpdate(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, string id,
        CompiledBulkPatch compiledPatch, string now, out string createdAtText, CancellationToken cancellationToken, string? databaseKey = null)
    {
        createdAtText = string.Empty;
        cancellationToken.ThrowIfCancellationRequested();
        var sql = GetOrBuildDirectUpdateSql(compiled, compiledPatch);
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return MapWriteError(prepErr); }

        StoredDocument? stored;
        var healthy = false;
        try
        {
            var compact = CompactStorageEnabled;
            var dictId = compact ? GetCollectionDictIdRaw(db, databaseKey, compiled) : 0UL;
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            raw.sqlite3_bind_text(stmt, 2, now);
            for (var i = 0; i < compiledPatch.TypedColumns.Count; i++) { BindPatchedColumnValue(stmt, i + 3, compiled, compiledPatch.TypedColumns[i], compact, dictId); }
            if (StepReturningDocOnly(db, stmt, compiled, out stored, out createdAtText) is { } stepErr) { return MapWriteError(stepErr); }
            healthy = true;
        }
        finally { lease.Return(healthy); }

        return stored is null ? new DocumentNotFound(compiled.Schema.Name, id) : stored;
    }
}
