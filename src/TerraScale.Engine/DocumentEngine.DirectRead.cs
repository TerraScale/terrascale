using System.Buffers;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct RawJsonWritten(int ByteCount);

public readonly union GetDocumentJsonOutcome(
    RawJsonWritten,
    CollectionNotFound,
    DocumentNotFound,
    EngineValidationFailure,
    StorageFailure);

public readonly union QueryJsonOutcome(
    RawJsonWritten,
    CollectionNotFound,
    EngineValidationFailure,
    StorageFailure);

public sealed partial class DocumentEngine
{
    [ThreadStatic]
    private static Utf8JsonWriter? _directJsonWriter;

    private readonly union DirectCountOutcome(long, StorageFailure);

    public ValueTask<GetDocumentJsonOutcome> GetDocumentJsonAsync(
        string databaseKey,
        string collectionName,
        string id,
        IReadOnlyList<string>? select,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!Identifiers.IsValidDocumentId(id))
        {
            return ValueTask.FromResult<GetDocumentJsonOutcome>(new EngineValidationFailure("Invalid document id."));
        }
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            return ValueTask.FromResult<GetDocumentJsonOutcome>(new EngineValidationFailure("Collection name is required."));
        }
        if (ValidateSelect(select) is { } selectError)
        {
            return ValueTask.FromResult<GetDocumentJsonOutcome>(new EngineValidationFailure(selectError));
        }
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<GetDocumentJsonOutcome>(new DocumentNotFound(collectionName, id));
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<GetDocumentJsonOutcome>(cancellationToken);
        }

        if (_hot.TryEnterReader(databaseKey) is { } hotSlot)
        {
            if (hotSlot.Catalog is { } catalog && hotSlot.TryRentOpenConnection(out var cached))
            {
                using var connScope = new HotConnectionScope(cached, hotSlot, pooledInSlot: true);
                return ValueTask.FromResult(ExecuteGetDocumentJsonSync(connScope.Connection, catalog, collectionName, id, select, output, cancellationToken));
            }

            return GetDocumentJsonHotSlowAsync(hotSlot, collectionName, id, select, output, cancellationToken);
        }

        return GetDocumentJsonColdAsync(databaseKey, collectionName, id, select, output, cancellationToken);
    }

    public async ValueTask<QueryJsonOutcome> QueryJsonAsync(
        string databaseKey,
        string collectionName,
        QueryRequest request,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (ValidateQueryRequest(collectionName, request) is { } invalid)
        {
            return new EngineValidationFailure(invalid);
        }

        if (request.Include is { Count: > 0 })
        {
            var fallback = await QueryAsync(databaseKey, collectionName, request, cancellationToken).ConfigureAwait(false);
            return SerializeQueryOutcome(fallback, output);
        }

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var singleStatement = !request.IncludeTotal;
        return openOutcome switch
        {
            HotConnectionScope connScope when singleStatement => await RunSingleReadAsync<QueryJsonOutcome>(
                connScope,
                scope => LoadAndQueryJsonAsync(databaseKey, connScope.Slot, scope, collectionName, request, output, scope.Token),
                static failure => failure,
                useDeadline: true,
                cancellationToken).ConfigureAwait(false),
            HotConnectionScope connScope => await RunReadAsync<QueryJsonOutcome>(
                connScope,
                scope => LoadAndQueryJsonAsync(databaseKey, connScope.Slot, scope, collectionName, request, output, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => WriteEmptyQueryJson(output, request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<GetDocumentJsonOutcome> GetDocumentJsonHotSlowAsync(
        DbLeaseSlot slot,
        string collectionName,
        string id,
        IReadOnlyList<string>? select,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken)
    {
        if (slot.TryRentOpenConnection(out var cached))
        {
            return await RunGetDocumentJsonScopeAsync(new HotConnectionScope(cached, slot, pooledInSlot: true), slot, collectionName, id, select, output, cancellationToken).ConfigureAwait(false);
        }

        var opened = await OpenHotSlotSlowAsync(slot, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope connScope => await RunGetDocumentJsonScopeAsync(connScope, slot, collectionName, id, select, output, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<GetDocumentJsonOutcome> GetDocumentJsonColdAsync(
        string databaseKey,
        string collectionName,
        string id,
        IReadOnlyList<string>? select,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken)
    {
        var openOutcome = await OpenColdExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunGetDocumentJsonScopeAsync(connScope, _hot.Peek(databaseKey), collectionName, id, select, output, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new DocumentNotFound(collectionName, id),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<GetDocumentJsonOutcome> RunGetDocumentJsonScopeAsync(
        HotConnectionScope connScope,
        DbLeaseSlot? slot,
        string collectionName,
        string id,
        IReadOnlyList<string>? select,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            var loaded = await LoadCatalogForSlotAsync(slot, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog => ExecuteGetDocumentJsonSync(conn, catalog, collectionName, id, select, output, cancellationToken),
            };
        }
    }

    private static GetDocumentJsonOutcome ExecuteGetDocumentJsonSync(
        SqliteConnection conn,
        CompiledSchemaCatalog catalog,
        string collectionName,
        string id,
        IReadOnlyList<string>? select,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled))
        {
            return new CollectionNotFound(collectionName);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var projection = ResolveProjection(compiled, compiled.Schema, select, includes: null, catalog.Schemas);
        var sql = projection is not null
            ? $"SELECT {DocumentCodec.BuildProjectedSelectColumns(projection, "t0")} FROM {compiled.QuotedTable} t0 WHERE t0.id = ?1 LIMIT 1;"
            : compiled.SelectByIdPositionalSql;
        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr)
        {
            return MapDirectReadFailure(prepErr);
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                var projectedNames = BuildProjectedFieldNames(compiled, projection);
                var startCount = output.WrittenCount;
                var writer = RentDirectJsonWriter(output);
                try
                {
                    WriteDirectDocumentRaw(writer, compiled, projection, projectedNames, stmt);
                    writer.Flush();
                }
                finally
                {
                    ReturnDirectJsonWriter(writer);
                }

                healthy = true;
                return new RawJsonWritten(output.WrittenCount - startCount);
            }
            if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
                return new DocumentNotFound(compiled.Schema.Name, id);
            }
            if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return MapDirectReadFailure(SqliteRaw.MapError(db, rc));
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private async ValueTask<QueryJsonOutcome> LoadAndQueryJsonAsync(
        string databaseKey,
        DbLeaseSlot? slot,
        ReadScope scope,
        string collectionName,
        QueryRequest request,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogForSlotAsync(slot ?? _hot.Peek(databaseKey), scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => ExecuteQueryJsonSync(scope, catalog, collectionName, request, output, cancellationToken),
        };
    }

    private static QueryJsonOutcome ExecuteQueryJsonSync(
        ReadScope scope,
        CompiledSchemaCatalog catalog,
        string collectionName,
        QueryRequest request,
        ArrayBufferWriter<byte> output,
        CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled))
        {
            return new CollectionNotFound(collectionName);
        }

        var schema = compiled.Schema;
        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, catalog.Schemas, "t0");
        var keysOutcome = QueryCompiler.BuildSortKeys(schema, request.Sort, "t0");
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

        var table = compiled.QuotedTable;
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
        var projectedNames = BuildProjectedFieldNames(compiled, projection);
        var selectCols = projection is not null
            ? DocumentCodec.BuildProjectedSelectColumns(projection, "t0")
            : compiled.SelectColumnsT0;
        var keyOrdinal = projection is not null
            ? projection.SelectColumnCount
            : compiled.SelectColumnCount;
        var keyCols = QueryCompiler.KeyColumnsSql(keys);
        var keyCount = keys.Count;
        var sql = $"SELECT {selectCols}, {keyCols} FROM {table} t0 WHERE {predicate} ORDER BY {QueryCompiler.OrderBySql(keys)} LIMIT @_limit OFFSET @_offset;";

        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr)
        {
            return MapDirectReadFailure(prepErr);
        }

        var startCount = output.WrittenCount;
        var writer = RentDirectJsonWriter(output);
        try
        {
            var rowCount = 0;
            object?[]? lastKeys = null;
            var healthy = false;
            try
            {
                var stmt = lease.Stmt!;
                SqliteRaw.BindNamedParameters(stmt, queryParams);
                writer.WriteStartObject();
                writer.WriteStartArray("items"u8);

                int rc;
                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    WriteDirectDocumentRaw(writer, compiled, projection, projectedNames, stmt);
                    rowCount++;
                    if (keyCount > 0 && rowCount == request.Limit)
                    {
                        lastKeys = ReadKeyArrayRaw(stmt, keyOrdinal, keyCount);
                    }
                }

                if (rc != raw.SQLITE_DONE)
                {
                    if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    return MapDirectReadFailure(SqliteRaw.MapError(db, rc));
                }

                healthy = true;
            }
            finally
            {
                lease.Return(healthy);
            }

            writer.WriteEndArray();

            long total = -1;
            if (request.IncludeTotal)
            {
                var canDeriveTotal = request.Cursor is null
                    && ((request.Offset == 0 && rowCount < request.Limit)
                        || (request.Offset > 0 && rowCount > 0 && rowCount < request.Limit));
                if (canDeriveTotal)
                {
                    total = request.Offset + rowCount;
                }
                else
                {
                    var countOutcome = ExecuteCountRaw(db, $"SELECT COUNT(*) FROM {table} t0 WHERE {where.Sql};", where.Parameters, cancellationToken);
                    switch (countOutcome)
                    {
                        case long count:
                            total = count;
                            break;
                        case StorageFailure failure:
                            return failure;
                    }
                }
            }

            var nextCursor = lastKeys is not null ? QueryCompiler.EncodeCursor(keys, lastKeys) : null;
            writer.WriteNumber("total"u8, total);
            writer.WriteNumber("limit"u8, request.Limit);
            writer.WriteNumber("offset"u8, request.Offset);
            if (nextCursor is not null)
            {
                writer.WriteString("nextCursor"u8, nextCursor);
            }
            writer.WriteEndObject();
            writer.Flush();
            return new RawJsonWritten(output.WrittenCount - startCount);
        }
        finally
        {
            ReturnDirectJsonWriter(writer);
        }
    }

    private static DirectCountOutcome ExecuteCountRaw(
        sqlite3 db,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr)
        {
            return MapDirectReadFailure(prepErr);
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, parameters);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                var count = raw.sqlite3_column_int64(stmt, 0);
                healthy = true;
                return count;
            }
            if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
                return 0L;
            }
            if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return MapDirectReadFailure(SqliteRaw.MapError(db, rc));
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private static void WriteDirectDocumentRaw(
        Utf8JsonWriter writer,
        CompiledCollection compiled,
        ProjectedSelectPlan? projection,
        JsonEncodedText[]? projectedNames,
        sqlite3_stmt stmt)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, raw.sqlite3_column_blob(stmt, 0));
        WriteStoredTimestamp(writer, "createdAt"u8, raw.sqlite3_column_blob(stmt, 1));
        WriteStoredTimestamp(writer, "updatedAt"u8, raw.sqlite3_column_blob(stmt, 2));
        writer.WritePropertyName("data"u8);

        var mode = projection?.Mode ?? compiled.Schema.Mode;
        if (mode == CollectionMode.Schemaless)
        {
            var dataSpan = raw.sqlite3_column_blob(stmt, 3);
            if (projection is null)
            {
                WriteSchemalessDirectData(writer, dataSpan);
            }
            else
            {
                writer.WriteStartObject();
                if (projection.ExtraWhitelist is { Count: > 0 } whitelist && !DocumentCodec.IsEmptyJsonObject(dataSpan))
                {
                    WriteRawExtraProperties(writer, dataSpan, excludeFields: null, whitelist);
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
            WriteRawFieldValue(writer, fields[i].Type, stmt, 3 + i);
        }

        var includeExtra = projection is not null ? projection.IncludeExtra : mode == CollectionMode.Hybrid;
        if (includeExtra)
        {
            var extraSpan = raw.sqlite3_column_blob(stmt, 3 + fieldCount);
            if (!DocumentCodec.IsEmptyJsonObject(extraSpan))
            {
                WriteRawExtraProperties(writer, extraSpan, compiled.FieldMap, projection?.ExtraWhitelist);
            }
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteSchemalessDirectData(Utf8JsonWriter writer, ReadOnlySpan<byte> dataSpan)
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
                writer.WriteRawValue(dataSpan, skipInputValidation: false);
                return;
            }
            catch (JsonException)
            {
            }
        }

        writer.WriteStartObject();
        WriteRawExtraProperties(writer, dataSpan, excludeFields: null, whitelist: null);
        writer.WriteEndObject();
    }

    private static void WriteStoredTimestamp(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 28
            && utf8[4] == (byte)'-'
            && utf8[7] == (byte)'-'
            && utf8[10] == (byte)'T'
            && utf8[13] == (byte)':'
            && utf8[16] == (byte)':'
            && utf8[19] == (byte)'.'
            && utf8[27] == (byte)'Z')
        {
            var fracEnd = 27;
            while (fracEnd > 20 && utf8[fracEnd - 1] == (byte)'0')
            {
                fracEnd--;
            }
            if (fracEnd == 20)
            {
                fracEnd = 19;
            }

            Span<byte> formatted = stackalloc byte[33];
            utf8[..fracEnd].CopyTo(formatted);
            "+00:00"u8.CopyTo(formatted[fracEnd..]);
            writer.WriteString(propertyName, formatted[..(fracEnd + 6)]);
            return;
        }

        writer.WriteString(propertyName, QueryCompiler.ParseTimestampUtf8(utf8));
    }

    private static JsonEncodedText[]? BuildProjectedFieldNames(CompiledCollection compiled, ProjectedSelectPlan? projection)
    {
        if (projection is null || projection.TypedFields.Count == 0)
        {
            return null;
        }

        var names = new JsonEncodedText[projection.TypedFields.Count];
        for (var i = 0; i < projection.TypedFields.Count; i++)
        {
            var fieldName = projection.TypedFields[i].Name;
            names[i] = compiled.FieldIndexMap.TryGetValue(fieldName, out var fieldIndex)
                ? compiled.EncodedFieldNames[fieldIndex]
                : JsonEncodedText.Encode(fieldName);
        }

        return names;
    }

    private static RawJsonWritten WriteEmptyQueryJson(ArrayBufferWriter<byte> output, long total, int limit, int offset)
    {
        var startCount = output.WrittenCount;
        var writer = RentDirectJsonWriter(output);
        try
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items"u8);
            writer.WriteEndArray();
            writer.WriteNumber("total"u8, total);
            writer.WriteNumber("limit"u8, limit);
            writer.WriteNumber("offset"u8, offset);
            writer.WriteEndObject();
            writer.Flush();
        }
        finally
        {
            ReturnDirectJsonWriter(writer);
        }

        return new RawJsonWritten(output.WrittenCount - startCount);
    }

    private static QueryJsonOutcome SerializeQueryOutcome(QueryDocumentsOutcome outcome, ArrayBufferWriter<byte> output) => outcome switch
    {
        QueryResponse resp => WriteQueryResponseJson(resp, output),
        CollectionNotFound nf => nf,
        EngineValidationFailure v => v,
        StorageFailure f => f,
    };

    private static RawJsonWritten WriteQueryResponseJson(QueryResponse resp, ArrayBufferWriter<byte> output)
    {
        var startCount = output.WrittenCount;
        var writer = RentDirectJsonWriter(output);
        try
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items"u8);
            for (var i = 0; i < resp.Items.Count; i++)
            {
                var doc = resp.Items[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, doc.Id);
                writer.WriteString("createdAt"u8, doc.CreatedAt);
                writer.WriteString("updatedAt"u8, doc.UpdatedAt);
                writer.WritePropertyName("data"u8);
                writer.WriteStartObject();
                foreach (var kvp in doc.Data)
                {
                    writer.WritePropertyName(kvp.Key);
                    kvp.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteNumber("total"u8, resp.Total);
            writer.WriteNumber("limit"u8, resp.Limit);
            writer.WriteNumber("offset"u8, resp.Offset);
            if (resp.NextCursor is not null)
            {
                writer.WriteString("nextCursor"u8, resp.NextCursor);
            }
            writer.WriteEndObject();
            writer.Flush();
        }
        finally
        {
            ReturnDirectJsonWriter(writer);
        }

        return new RawJsonWritten(output.WrittenCount - startCount);
    }

    private static object?[] ReadKeyArrayRaw(sqlite3_stmt stmt, int start, int count)
    {
        var keys = new object?[count];
        for (var i = 0; i < count; i++)
        {
            var col = start + i;
            keys[i] = raw.sqlite3_column_type(stmt, col) switch
            {
                raw.SQLITE_NULL => null,
                raw.SQLITE_INTEGER => raw.sqlite3_column_int64(stmt, col),
                raw.SQLITE_FLOAT => raw.sqlite3_column_double(stmt, col),
                raw.SQLITE_TEXT => raw.sqlite3_column_text(stmt, col).utf8_to_string(),
                raw.SQLITE_BLOB => raw.sqlite3_column_blob(stmt, col).ToArray(),
                _ => null,
            };
        }

        return keys;
    }

    private static StorageFailure MapDirectReadFailure(SqliteWriteOutcome error) => error switch
    {
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        _ => new StorageFailure(SqliteRaw.ExtractErrorDetail(error)),
    };

    private static Utf8JsonWriter RentDirectJsonWriter(ArrayBufferWriter<byte> output)
    {
        var writer = _directJsonWriter;
        if (writer is not null)
        {
            _directJsonWriter = null;
            writer.Reset(output);
            return writer;
        }

        return new Utf8JsonWriter(output, EngineJson.FastWriterOptions);
    }

    private static void ReturnDirectJsonWriter(Utf8JsonWriter writer)
    {
        writer.Reset();
        _directJsonWriter = writer;
    }
}
