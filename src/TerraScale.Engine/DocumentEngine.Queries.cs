using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxQueryLimit = 1000;

    private const int MaxSelectFields = 256;

    private const int MaxSearchLimit = 200;

    private static readonly string SearchTokensExceededMessage = $"Search query may contain at most {QueryLimits.MaxSearchTokens} terms.";

    public async ValueTask<GetDocumentOutcome> GetDocumentAsync(
        string databaseKey,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include = null,
        IReadOnlyList<string>? select = null,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new EngineValidationFailure("Invalid document id.");
        }
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            return new EngineValidationFailure("Collection name is required.");
        }
        if (ValidateSelect(select) is { } selectError)
        {
            return new EngineValidationFailure(selectError);
        }
        if (ValidateIncludes(include) is { } includeError)
        {
            return new EngineValidationFailure(includeError);
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<GetDocumentOutcome>(
                conn,
                scope => LoadAndGetDocumentAsync(scope, collectionName, id, include, select, cancellationToken),
                static detail => new StorageFailure(detail),
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new DocumentNotFound(collectionName, id),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<QueryDocumentsOutcome> QueryAsync(
        string databaseKey,
        string collectionName,
        QueryRequest request,
        CancellationToken cancellationToken = default)
    {
        if (ValidateQueryRequest(collectionName, request) is { } invalid)
        {
            return new EngineValidationFailure(invalid);
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<QueryDocumentsOutcome>(
                conn,
                scope => LoadAndQueryAsync(scope, collectionName, request, cancellationToken),
                static detail => new StorageFailure(detail),
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<AggregateDocumentsOutcome> AggregateAsync(
        string databaseKey,
        string collectionName,
        AggregateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(collectionName))
        {
            return new EngineValidationFailure("Aggregate request and collection are required.");
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<AggregateDocumentsOutcome>(
                conn,
                scope => LoadAndAggregateAsync(scope, collectionName, request, cancellationToken),
                static detail => new StorageFailure(detail),
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new AggregateResponse([]),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<QueryDocumentsOutcome> SearchAsync(
        string databaseKey,
        string collectionName,
        SearchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return new EngineValidationFailure("Search query cannot be empty.");
        }
        if (ValidateSearchRequest(collectionName, request) is { } invalid)
        {
            return new EngineValidationFailure(invalid);
        }

        var ftsQuery = BuildSafeFtsQuery(request.Query);
        if (ftsQuery.Tokens > QueryLimits.MaxSearchTokens)
        {
            return new EngineValidationFailure(SearchTokensExceededMessage);
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<QueryDocumentsOutcome>(
                conn,
                scope => LoadAndSearchAsync(scope, collectionName, request, ftsQuery.Expression, cancellationToken),
                static detail => new StorageFailure(detail),
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static string? ValidateSearchRequest(string collectionName, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return "Search query cannot be empty.";
        }
        if (request.Query.Length > QueryLimits.MaxSearchQueryLength)
        {
            return $"Search query may be at most {QueryLimits.MaxSearchQueryLength} characters.";
        }
        if (request.Limit is < 1 or > MaxSearchLimit)
        {
            return $"Search limit must be between 1 and {MaxSearchLimit}.";
        }
        if (request.Offset < 0)
        {
            return "Search offset must be non-negative.";
        }
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            return "Collection name is required.";
        }
        return ValidateSelect(request.Select) ?? ValidateIncludes(request.Include);
    }

    private static string? ValidateQueryRequest(string collectionName, QueryRequest? request)
    {
        if (request is null)
        {
            return "Query request body is required.";
        }
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            return "Collection name is required.";
        }
        if (request.Limit is < 1 or > MaxQueryLimit)
        {
            return $"Limit must be between 1 and {MaxQueryLimit}.";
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

    private static string? ValidateSelect(IReadOnlyList<string>? select)
    {
        if (select is null)
        {
            return null;
        }
        if (select.Count > MaxSelectFields)
        {
            return $"Select accepts at most {MaxSelectFields} fields.";
        }
        for (var i = 0; i < select.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(select[i]))
            {
                return $"Select entry {i} must name a field.";
            }
        }

        return null;
    }

    private static async ValueTask<GetDocumentOutcome> LoadAndGetDocumentAsync(
        ReadScope scope,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include,
        IReadOnlyList<string>? select,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            Dictionary<string, CollectionDefinition> schemas => ProjectSingle(
                await ExecuteGetDocumentAsync(scope, collectionName, id, include, schemas, cancellationToken).ConfigureAwait(false),
                select,
                include),
        };
    }

    private static GetDocumentOutcome ProjectSingle(
        GetDocumentOutcome outcome,
        IReadOnlyList<string>? select,
        IReadOnlyList<IncludeSpec>? include) => outcome switch
    {
        StoredDocument doc => ProjectSelect([doc], select, include)[0],
        CollectionNotFound nf => nf,
        DocumentNotFound dnf => dnf,
        EngineValidationFailure v => v,
        StorageFailure f => f,
    };

    private static async ValueTask<GetDocumentOutcome> ExecuteGetDocumentAsync(
        ReadScope scope,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var fetched = await FetchSingleAsync(scope.Conn, scope.Tx, schema, id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument doc => await HydrateSingleAsync(scope, schema, doc, include, schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<GetDocumentOutcome> HydrateSingleAsync(
        ReadScope scope,
        CollectionDefinition schema,
        StoredDocument doc,
        IReadOnlyList<IncludeSpec>? include,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (include is null || include.Count == 0)
        {
            return doc;
        }
        var expanded = await HydrateIncludesAsync(scope, schema, [doc], include, schemas, depth: 0, cancellationToken).ConfigureAwait(false);
        return expanded switch
        {
            IReadOnlyList<StoredDocument> list => list[0],
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> LoadAndQueryAsync(
        ReadScope scope,
        string collectionName,
        QueryRequest request,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            Dictionary<string, CollectionDefinition> schemas => await ExecuteQueryAsync(scope, collectionName, request, schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private readonly record struct QueryPlan(
        CollectionDefinition Schema,
        CompiledWhere Where,
        IReadOnlyList<SortKey> Keys,
        CursorPredicate? Cursor);

    private static async ValueTask<QueryDocumentsOutcome> ExecuteQueryAsync(
        ReadScope scope,
        string collectionName,
        QueryRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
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
            CompiledWhere compiled => compiled,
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
                CursorPredicate predicate => predicate,
                QueryCompileError => null,
            };
        }

        var plan = new QueryPlan(schema, where, keys, cursor);
        if (!request.IncludeTotal)
        {
            return await FetchQueryRowsAsync(scope, plan, request, -1, schemas, cancellationToken).ConfigureAwait(false);
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var countOutcome = await SqliteAdapter.ScalarAsync(
            scope.Conn,
            scope.Tx,
            $"SELECT COUNT(*) FROM {table} t0 WHERE {where.Sql};",
            where.Parameters,
            cancellationToken).ConfigureAwait(false);

        return countOutcome switch
        {
            SqliteScalarValue sv => await FetchQueryRowsAsync(scope, plan, request, ToInt64(sv.Value), schemas, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
        };
    }

    private readonly record struct KeyedRow(StoredDocument Doc, object?[] Keys);

    private static async ValueTask<QueryDocumentsOutcome> FetchQueryRowsAsync(
        ReadScope scope,
        QueryPlan plan,
        QueryRequest request,
        long total,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var schema = plan.Schema;
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var queryParams = new List<(string Name, object? Value)>(plan.Where.Parameters.Count + plan.Keys.Count + 2);
        queryParams.AddRange(plan.Where.Parameters);
        var predicate = plan.Where.Sql;
        if (plan.Cursor is { } cursor)
        {
            queryParams.AddRange(cursor.Parameters);
            predicate = $"({predicate}) AND {cursor.Sql}";
        }
        queryParams.Add(("@_limit", request.Limit));
        queryParams.Add(("@_offset", request.Offset));

        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var keyOrdinal = DocumentCodec.SelectColumnCount(schema);
        var keyCols = string.Join(", ", plan.Keys.Select(static k => k.Sql));
        var keyCount = plan.Keys.Count;
        var rowsOutcome = await SqliteAdapter.QueryAsync(
            scope.Conn,
            scope.Tx,
            $"SELECT {selectCols}, {keyCols} FROM {table} t0 WHERE {predicate} ORDER BY {QueryCompiler.OrderBySql(plan.Keys)} LIMIT @_limit OFFSET @_offset;",
            queryParams,
            reader => new KeyedRow(DocumentCodec.ReadRow(schema, reader), ReadKeys(reader, keyOrdinal, keyCount)),
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<KeyedRow> rows => await FinalizeQueryRowsAsync(scope, plan, rows, request, total, schemas, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static object?[] ReadKeys(SqliteDataReader reader, int start, int count)
    {
        var keys = new object?[count];
        for (var i = 0; i < count; i++)
        {
            keys[i] = reader.IsDBNull(start + i) ? null : reader.GetValue(start + i);
        }
        return keys;
    }

    private static async ValueTask<QueryDocumentsOutcome> FinalizeQueryRowsAsync(
        ReadScope scope,
        QueryPlan plan,
        IReadOnlyList<KeyedRow> keyed,
        QueryRequest request,
        long total,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var rows = new StoredDocument[keyed.Count];
        for (var i = 0; i < keyed.Count; i++)
        {
            rows[i] = keyed[i].Doc;
        }

        var nextCursor = keyed.Count == request.Limit && keyed.Count > 0
            ? QueryCompiler.EncodeCursor(plan.Keys, keyed[^1].Keys)
            : null;

        if (request.Include is { Count: > 0 } includes && rows.Length > 0)
        {
            var hydrated = await HydrateIncludesAsync(scope, plan.Schema, rows, includes, schemas, depth: 0, cancellationToken).ConfigureAwait(false);
            return hydrated switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(ProjectSelect(expanded, request.Select, includes), total, request.Limit, request.Offset, nextCursor),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }

        return new QueryResponse(ProjectSelect(rows, request.Select, request.Include), total, request.Limit, request.Offset, nextCursor);
    }

    private static IReadOnlyList<StoredDocument> ProjectSelect(
        IReadOnlyList<StoredDocument> items,
        IReadOnlyList<string>? select,
        IReadOnlyList<IncludeSpec>? includes)
    {
        if (select is not { Count: > 0 })
        {
            return items;
        }

        var allowed = new List<string>(select.Count + (includes?.Count ?? 0));
        allowed.AddRange(select);
        if (includes is not null)
        {
            for (var i = 0; i < includes.Count; i++)
            {
                allowed.Add(IncludePropertyName(includes[i]));
            }
        }

        var projected = new StoredDocument[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            projected[i] = DocumentCodec.ApplySelect(items[i], allowed);
        }
        return projected;
    }

    private static long ToInt64(object? value) => value switch
    {
        null => 0L,
        long l => l,
        _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
    };
}
