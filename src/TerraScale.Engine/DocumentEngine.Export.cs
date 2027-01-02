using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct ExportCompleted(int Count);

public readonly union ExportStreamOutcome(
    ExportCompleted,
    CollectionNotFound,
    EngineValidationFailure,
    StorageFailure);

public sealed partial class DocumentEngine
{
    public const int MaxExportLimit = 50_000;

    private const int ExportFlushThresholdBytes = 64 * 1024;

    public async ValueTask<ExportStreamOutcome> ExportCollectionAsync(
        string databaseKey,
        string collectionName,
        QueryRequest request,
        bool ndjson,
        PipeWriter destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        if (ValidateExportRequest(collectionName, request) is { } invalid)
        {
            return new EngineValidationFailure(invalid);
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunExportOnConnectionAsync(conn, databaseKey, collectionName, request, ndjson, destination, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static string? ValidateExportRequest(string collectionName, QueryRequest? request)
    {
        if (request is null)
        {
            return "Query request body is required.";
        }
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            return "Collection name is required.";
        }
        if (request.Limit is < 1 or > MaxExportLimit)
        {
            return $"Limit must be between 1 and {MaxExportLimit}.";
        }
        if (request.Offset < 0)
        {
            return "Offset must be non-negative.";
        }
        if (request.Cursor is not null && request.Offset > 0)
        {
            return "Cursor and offset cannot be combined.";
        }
        return ValidateSelect(request.Select) ?? ValidateIncludes(request.Include);
    }

    private static async ValueTask<StorageFailure?> FlushExportAsync(PipeWriter destination, CancellationToken cancellationToken)
    {
        var flushed = await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return flushed.IsCanceled || flushed.IsCompleted
            ? new StorageFailure("The export destination stopped accepting data.")
            : null;
    }

    private async ValueTask<ExportStreamOutcome> RunExportOnConnectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        QueryRequest request,
        bool ndjson,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            EnsureDictionariesLoadedRaw(SqliteRaw.GetHandle(conn), databaseKey);
            var loaded = await LoadCatalogAsync(databaseKey, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog => await ExecuteExportCatalogAsync(conn, catalog, collectionName, request, ndjson, destination, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<ExportStreamOutcome> ExecuteExportCatalogAsync(
        SqliteConnection conn,
        CompiledSchemaCatalog catalog,
        string collectionName,
        QueryRequest request,
        bool ndjson,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled))
        {
            return new CollectionNotFound(collectionName);
        }

        var schema = compiled.Schema;
        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, catalog.Schemas, "t0", compiled: compiled);
        var keysOutcome = QueryCompiler.BuildSortKeys(schema, request.Sort, "t0", compiled: compiled);
        if (whereOutcome is QueryCompileError whereError)
        {
            return new EngineValidationFailure(whereError.Message);
        }
        if (keysOutcome is QueryCompileError sortError)
        {
            return new EngineValidationFailure(sortError.Message);
        }

        var where = whereOutcome switch
        {
            CompiledWhere w => w,
            QueryCompileError => new CompiledWhere("1 = 0", []),
        };
        var keys = keysOutcome switch
        {
            IReadOnlyList<SortKey> list => list,
            QueryCompileError => [],
        };

        CursorPredicate? cursor = null;
        if (request.Cursor is { } rawCursor)
        {
            var decoded = QueryCompiler.DecodeCursor(rawCursor, keys);
            if (decoded is QueryCompileError cursorError)
            {
                return new EngineValidationFailure(cursorError.Message);
            }
            cursor = decoded switch
            {
                CursorPredicate decodedCursor => decodedCursor,
                QueryCompileError => null,
            };
        }

        if (request.Include is { Count: > 0 })
        {
            var plan = new QueryPlan(schema, compiled, where, keys, cursor);
            return await ExportWithIncludesAsync(conn, catalog, plan, request, ndjson, destination, cancellationToken).ConfigureAwait(false);
        }

        var queryParams = new List<(string Name, object? Value)>(where.Parameters.Count + keys.Count + 2);
        queryParams.AddRange(where.Parameters);
        var predicate = where.Sql;
        if (cursor is { } activeCursor)
        {
            queryParams.AddRange(activeCursor.Parameters);
            predicate = $"({predicate}) AND {activeCursor.Sql}";
        }
        queryParams.Add(("@_limit", request.Limit));
        queryParams.Add(("@_offset", request.Offset));

        var projection = ResolveProjection(compiled, schema, request.Select, includes: null, catalog.Schemas);
        var orderBy = QueryCompiler.OrderBySql(keys);

        if (TryBuildNativeExportSelect(compiled, projection, out var nativeSelect, out var hasExtraCol, out var typedFieldCount))
        {
            return await ExecuteNativeJsonExportAsync(
                conn, compiled, projection, nativeSelect, predicate, orderBy, queryParams,
                hasExtraCol, typedFieldCount, ndjson, frame: null, destination, cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteWideExportAsync(
            conn, compiled, projection, predicate, orderBy, queryParams, ndjson, frame: null, destination, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryBuildNativeExportSelect(
        CompiledCollection compiled,
        ProjectedSelectPlan? projection,
        out string selectExpr,
        out bool hasExtraCol,
        out int typedFieldCount)
    {
        if (projection is null)
        {
            if (compiled.ExportSelectSqlExpr is { } prebuilt)
            {
                selectExpr = BuildCompactSafeExportSelectExpr(compiled, prebuilt);
                hasExtraCol = compiled.ExportHasExtraColumn;
                typedFieldCount = compiled.Schema.Mode == CollectionMode.Schemaless ? 0 : compiled.Schema.Fields.Count;
                return true;
            }

            selectExpr = string.Empty;
            hasExtraCol = false;
            typedFieldCount = 0;
            return false;
        }

        if (projection.Mode == CollectionMode.Schemaless)
        {
            hasExtraCol = projection.ExtraWhitelist is { Count: > 0 };
            typedFieldCount = 0;
            var schemaless = new StringBuilder(256);
            CompiledCollection.AppendExportRowHeader(schemaless);
            schemaless.Append("json('{}'))");
            if (hasExtraCol)
            {
                schemaless.Append(", CASE WHEN t0._data = '{}' THEN NULL ELSE t0._data END");
            }

            selectExpr = schemaless.ToString();
            return true;
        }

        if (projection.TypedFields.Count > CompiledCollection.MaxSqlJsonObjectFields
            || CompiledCollection.ContainsRealField(projection.TypedFields))
        {
            selectExpr = string.Empty;
            hasExtraCol = false;
            typedFieldCount = 0;
            return false;
        }

        var sb = new StringBuilder(256);
        CompiledCollection.AppendExportRowHeader(sb);
        AppendSafeJsonObjectFieldsSql(sb, projection.TypedFields, quotedFieldColumns: null);
        sb.Append(')');
        hasExtraCol = projection.IncludeExtra && projection.ExtraWhitelist is { Count: > 0 };
        if (hasExtraCol)
        {
            CompiledCollection.AppendExportExtraColumn(sb);
        }

        selectExpr = sb.ToString();
        typedFieldCount = projection.TypedFields.Count;
        return true;
    }

    private static string BuildCompactSafeExportSelectExpr(CompiledCollection compiled, string prebuilt)
    {
        var schema = compiled.Schema;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            var sb = new StringBuilder(256);
            CompiledCollection.AppendExportRowHeader(sb);
            sb.Append("CASE WHEN json_valid(ts_json(t0._data)) AND json_type(ts_json(t0._data)) = 'object' THEN json(ts_json(t0._data)) ELSE json('{}') END)");
            return sb.ToString();
        }

        var hasJson = false;
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Type == FieldType.Json) { hasJson = true; break; }
        }

        if (!hasJson) { return prebuilt; }

        var typed = new StringBuilder(256);
        CompiledCollection.AppendExportRowHeader(typed);
        AppendSafeJsonObjectFieldsSql(typed, schema.Fields, compiled.QuotedFieldColumns);
        typed.Append(')');
        if (schema.Mode == CollectionMode.Hybrid) { CompiledCollection.AppendExportExtraColumn(typed); }
        return typed.ToString();
    }

    private static void AppendSafeJsonObjectFieldsSql(StringBuilder sb, IReadOnlyList<FieldDefinition> fields, string[]? quotedFieldColumns)
    {
        if (fields.Count == 0) { sb.Append("json('{}')"); return; }
        sb.Append("json_object(");
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0) { sb.Append(", "); }
            var field = fields[i];
            var col = quotedFieldColumns is not null ? quotedFieldColumns[i] : Identifiers.Quote(Identifiers.FieldColumn(field.Name));
            sb.Append('\'').Append(field.Name).Append("', ");
            CompactWriteHelpers.AppendSafeFieldJsonExpr(sb, field.Type, col);
        }
        sb.Append(')');
    }

    private static async ValueTask<ExportStreamOutcome> ExecuteNativeJsonExportAsync(
        SqliteConnection conn,
        CompiledCollection compiled,
        ProjectedSelectPlan? projection,
        string selectExpr,
        string predicate,
        string orderBy,
        List<(string Name, object? Value)> queryParams,
        bool hasExtraCol,
        int typedFieldCount,
        bool ndjson,
        ExportFrame? frame,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT {selectExpr} FROM {compiled.QuotedTable} t0 WHERE {predicate} ORDER BY {orderBy} LIMIT @_limit OFFSET @_offset;";
        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.Prepare(db, sql, out var stmt) is { } prepErr)
        {
            return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var excludeFields = (projection?.Mode ?? compiled.Schema.Mode) == CollectionMode.Schemaless ? null : compiled.FieldMap;
        var whitelist = projection?.ExtraWhitelist;
        var cancelReg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => raw.sqlite3_interrupt((sqlite3)state!), db)
            : default;

        ArrayBufferWriter<byte>? extraBuf = null;
        Utf8JsonWriter? extraWriter = null;
        try
        {
            SqliteRaw.BindNamedParameters(stmt, queryParams);
            var count = 0;
            long pendingBytes = 0;
            var arrayOpen = false;

            int rc;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rc = raw.sqlite3_step(stmt);
                if (rc != raw.SQLITE_ROW)
                {
                    break;
                }
                if (!ndjson && !arrayOpen)
                {
                    var open = destination.GetSpan(1);
                    open[0] = (byte)'[';
                    destination.Advance(1);
                    arrayOpen = true;
                    pendingBytes = 1;
                }

                var docSpan = raw.sqlite3_column_blob(stmt, 0);
                if (frame is not null)
                {
                    pendingBytes += frame.Open(destination, ref docSpan, count);
                }

                var extraSpan = hasExtraCol ? DocumentCodec.DecodeColJson(stmt, 0, 1, out _) : default;
                var prefixByte = !ndjson && count > 0 ? (byte)',' : (byte)0;
                var suffixByte = ndjson ? (byte)'\n' : (byte)0;

                if (extraSpan.IsEmpty)
                {
                    var len = docSpan.Length + (prefixByte != 0 ? 1 : 0) + (suffixByte != 0 ? 1 : 0);
                    var dst = destination.GetSpan(len);
                    var pos = 0;
                    if (prefixByte != 0)
                    {
                        dst[pos++] = prefixByte;
                    }
                    docSpan.CopyTo(dst[pos..]);
                    pos += docSpan.Length;
                    if (suffixByte != 0)
                    {
                        dst[pos++] = suffixByte;
                    }
                    destination.Advance(pos);
                    pendingBytes += pos;
                }
                else
                {
                    pendingBytes += WriteSplicedExportRow(
                        destination, docSpan, extraSpan, excludeFields, whitelist,
                        typedFieldCount > 0, prefixByte, suffixByte, ref extraBuf, ref extraWriter);
                }

                count++;
                if (pendingBytes >= ExportFlushThresholdBytes)
                {
                    pendingBytes = 0;
                    if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                    {
                        return interrupted;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (rc != raw.SQLITE_DONE)
            {
                if (pendingBytes > 0)
                {
                    if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                    {
                        return interrupted;
                    }
                }

                return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
            }

            if (!ndjson)
            {
                if (!arrayOpen)
                {
                    var open = destination.GetSpan(1);
                    open[0] = (byte)'[';
                    destination.Advance(1);
                    pendingBytes = 1;
                }

                var close = destination.GetSpan(1);
                close[0] = (byte)']';
                destination.Advance(1);
                pendingBytes++;
            }

            if (pendingBytes > 0)
            {
                if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                {
                    return interrupted;
                }
            }

            return new ExportCompleted(count);
        }
        finally
        {
            extraWriter?.Dispose();
            if (extraBuf is not null)
            {
                EngineJson.ReleaseBuffer(extraBuf);
            }
            cancelReg.Dispose();
            stmt.Dispose();
        }
    }

    private static int WriteSplicedExportRow(
        PipeWriter destination,
        ReadOnlySpan<byte> docSpan,
        ReadOnlySpan<byte> extraSpan,
        Dictionary<string, FieldDefinition>? excludeFields,
        HashSet<string>? whitelist,
        bool hasTypedFields,
        byte prefixByte,
        byte suffixByte,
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
        WriteRawExtraProperties(extraWriter, extraSpan, excludeFields, whitelist, singleLine: suffixByte != 0);
        extraWriter.WriteEndObject();
        extraWriter.Flush();

        var extraObj = extraBuf.WrittenSpan;
        var hasInner = extraObj.Length > 2 && docSpan.Length >= 2;
        var inner = hasInner ? extraObj[1..^1] : default;
        var needComma = hasInner && hasTypedFields;
        var totalLen = docSpan.Length
            + (prefixByte != 0 ? 1 : 0)
            + (suffixByte != 0 ? 1 : 0)
            + (needComma ? 1 : 0)
            + inner.Length;

        var dst = destination.GetSpan(totalLen);
        var pos = 0;
        if (prefixByte != 0)
        {
            dst[pos++] = prefixByte;
        }

        if (hasInner)
        {
            var head = docSpan[..^2];
            head.CopyTo(dst[pos..]);
            pos += head.Length;
            if (needComma)
            {
                dst[pos++] = (byte)',';
            }
            inner.CopyTo(dst[pos..]);
            pos += inner.Length;
            dst[pos++] = (byte)'}';
            dst[pos++] = (byte)'}';
        }
        else
        {
            docSpan.CopyTo(dst[pos..]);
            pos += docSpan.Length;
        }

        if (suffixByte != 0)
        {
            dst[pos++] = suffixByte;
        }

        destination.Advance(pos);
        return pos;
    }

    private static async ValueTask<ExportStreamOutcome> ExecuteWideExportAsync(
        SqliteConnection conn,
        CompiledCollection compiled,
        ProjectedSelectPlan? projection,
        string predicate,
        string orderBy,
        List<(string Name, object? Value)> queryParams,
        bool ndjson,
        ExportFrame? frame,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        var selectCols = projection is not null
            ? DocumentCodec.BuildProjectedSelectColumns(projection, "t0")
            : compiled.SelectColumnsT0;
        var sql = $"SELECT {selectCols} FROM {compiled.QuotedTable} t0 WHERE {predicate} ORDER BY {orderBy} LIMIT @_limit OFFSET @_offset;";

        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.Prepare(db, sql, out var stmt) is { } prepErr)
        {
            return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        JsonEncodedText[]? projectedNames = null;
        if (projection is not null && projection.TypedFields.Count > 0)
        {
            projectedNames = new JsonEncodedText[projection.TypedFields.Count];
            for (var i = 0; i < projection.TypedFields.Count; i++)
            {
                var fName = projection.TypedFields[i].Name;
                projectedNames[i] = compiled.FieldIndexMap.TryGetValue(fName, out var fIdx)
                    ? compiled.EncodedFieldNames[fIdx]
                    : JsonEncodedText.Encode(fName);
            }
        }

        var cancelReg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => raw.sqlite3_interrupt((sqlite3)state!), db)
            : default;

        var writer = new Utf8JsonWriter(destination, EngineJson.FastWriterOptions);
        try
        {
            SqliteRaw.BindNamedParameters(stmt, queryParams);
            var count = 0;
            long pendingBytes = 0;
            long bytesAtLastFlush = 0;
            var arrayOpen = false;

            int rc;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rc = raw.sqlite3_step(stmt);
                if (rc != raw.SQLITE_ROW)
                {
                    break;
                }
                if (!ndjson && !arrayOpen)
                {
                    writer.WriteStartArray();
                    arrayOpen = true;
                }

                frame?.Note(raw.sqlite3_column_blob(stmt, 0), count);
                WriteExportDocumentRaw(writer, compiled, projection, projectedNames, stmt, ndjson, frame?.Collection);
                if (ndjson)
                {
                    writer.Flush();
                    pendingBytes += writer.BytesCommitted + 1;
                    var nl = destination.GetSpan(1);
                    nl[0] = (byte)'\n';
                    destination.Advance(1);
                    writer.Reset(destination);
                }
                count++;

                var bufferedBytes = ndjson ? pendingBytes : writer.BytesCommitted + writer.BytesPending - bytesAtLastFlush;
                if (bufferedBytes >= ExportFlushThresholdBytes)
                {
                    if (!ndjson)
                    {
                        writer.Flush();
                        bytesAtLastFlush = writer.BytesCommitted;
                    }
                    pendingBytes = 0;
                    if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                    {
                        return interrupted;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (rc != raw.SQLITE_DONE)
            {
                if (count > 0)
                {
                    writer.Flush();
                    if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                    {
                        return interrupted;
                    }
                }

                return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
            }

            if (!ndjson)
            {
                if (!arrayOpen)
                {
                    writer.WriteStartArray();
                }

                writer.WriteEndArray();
                writer.Flush();
            }
            if (!ndjson || pendingBytes > 0)
            {
                if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                {
                    return interrupted;
                }
            }

            return new ExportCompleted(count);
        }
        finally
        {
            writer.Dispose();
            cancelReg.Dispose();
            stmt.Dispose();
        }
    }

    private static void WriteExportDocumentRaw(
        Utf8JsonWriter writer,
        CompiledCollection compiled,
        ProjectedSelectPlan? projection,
        JsonEncodedText[]? projectedNames,
        sqlite3_stmt stmt,
        bool ndjson,
        string? collection)
    {
        writer.WriteStartObject();
        if (collection is not null)
        {
            writer.WriteString("collection"u8, collection);
        }

        writer.WriteString("id"u8, raw.sqlite3_column_blob(stmt, 0));
        writer.WriteString("createdAt"u8, QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 1)).ToUniversalTime());
        writer.WriteString("updatedAt"u8, QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 2)).ToUniversalTime());
        writer.WritePropertyName("data"u8);

        var mode = projection?.Mode ?? compiled.Schema.Mode;
        if (mode == CollectionMode.Schemaless)
        {
            var dataSpan = DocumentCodec.DecodeColJson(stmt, 0, 3, out _);
            if (projection is null)
            {
                WriteSchemalessExportData(writer, dataSpan, ndjson);
            }
            else
            {
                writer.WriteStartObject();
                if (projection.ExtraWhitelist is { Count: > 0 } whitelist && !DocumentCodec.IsEmptyJsonObject(dataSpan))
                {
                    WriteRawExtraProperties(writer, dataSpan, excludeFields: null, whitelist, singleLine: ndjson);
                }
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            return;
        }

        writer.WriteStartObject();
        var fields = projection is not null ? projection.TypedFields : compiled.Schema.Fields;
        var names = projectedNames ?? compiled.EncodedFieldNames;
        var fieldCount = fields.Count;
        for (var i = 0; i < fieldCount; i++)
        {
            writer.WritePropertyName(names[i]);
            WriteRawFieldValue(writer, fields[i].Type, stmt, 3 + i, singleLine: ndjson);
        }

        var includeExtra = projection is not null ? projection.IncludeExtra : mode == CollectionMode.Hybrid;
        if (includeExtra)
        {
            var extraSpan = DocumentCodec.DecodeColJson(stmt, 0, 3 + fieldCount, out _);
            if (!DocumentCodec.IsEmptyJsonObject(extraSpan))
            {
                WriteRawExtraProperties(writer, extraSpan, compiled.FieldMap, projection?.ExtraWhitelist, singleLine: ndjson);
            }
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteSingleLineJson(Utf8JsonWriter writer, ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8);
            using var document = JsonDocument.ParseValue(ref reader);
            if (!reader.Read())
            {
                document.RootElement.WriteTo(writer);
                return;
            }
        }
        catch (JsonException)
        {
        }

        writer.WriteStringValue(utf8);
    }

    private static void WriteSchemalessExportData(Utf8JsonWriter writer, ReadOnlySpan<byte> dataSpan, bool ndjson)
    {
        if (DocumentCodec.IsEmptyJsonObject(dataSpan))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        if (dataSpan[0] == (byte)'{')
        {
            try
            {
                if (ndjson && dataSpan.IndexOfAny((byte)'\r', (byte)'\n') >= 0)
                {
                    WriteSingleLineJson(writer, dataSpan);
                    return;
                }

                writer.WriteRawValue(dataSpan, skipInputValidation: false);
                return;
            }
            catch (JsonException)
            {
            }
        }

        writer.WriteStartObject();
        writer.WriteEndObject();
    }
}
