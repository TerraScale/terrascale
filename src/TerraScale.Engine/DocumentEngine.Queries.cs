using Microsoft.Data.Sqlite;
using SQLitePCL;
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

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope when include is { Count: > 0 } => await RunReadAsync<GetDocumentOutcome>(
                connScope,
                scope => LoadAndGetDocumentAsync(databaseKey, scope, collectionName, id, include, select, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            HotConnectionScope connScope => await RunSingleReadAsync<GetDocumentOutcome>(
                connScope,
                scope => LoadAndGetDocumentAsync(databaseKey, scope, collectionName, id, include, select, scope.Token),
                static failure => failure,
                useDeadline: false,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new DocumentNotFound(collectionName, id),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var singleStatement = !request.IncludeTotal && request.Include is not { Count: > 0 };
        return openOutcome switch
        {
            HotConnectionScope connScope when singleStatement => await RunSingleReadAsync<QueryDocumentsOutcome>(
                connScope,
                scope => LoadAndQueryAsync(databaseKey, scope, collectionName, request, scope.Token),
                static failure => failure,
                useDeadline: true,
                cancellationToken).ConfigureAwait(false),
            HotConnectionScope connScope => await RunReadAsync<QueryDocumentsOutcome>(
                connScope,
                scope => LoadAndQueryAsync(databaseKey, scope, collectionName, request, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunSingleReadAsync<AggregateDocumentsOutcome>(
                connScope,
                scope => LoadAndAggregateAsync(databaseKey, scope, collectionName, request, scope.Token),
                static failure => failure,
                useDeadline: true,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new AggregateResponse([]),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var singleStatement = request.Include is not { Count: > 0 } && (!request.IncludeTotal || request.Offset == 0);
        return openOutcome switch
        {
            HotConnectionScope connScope when singleStatement => await RunSingleReadAsync<QueryDocumentsOutcome>(
                connScope,
                scope => LoadAndSearchAsync(databaseKey, scope, collectionName, request, ftsQuery.Expression, scope.Token),
                static failure => failure,
                useDeadline: true,
                cancellationToken).ConfigureAwait(false),
            HotConnectionScope connScope => await RunReadAsync<QueryDocumentsOutcome>(
                connScope,
                scope => LoadAndSearchAsync(databaseKey, scope, collectionName, request, ftsQuery.Expression, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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

    private async ValueTask<GetDocumentOutcome> LoadAndGetDocumentAsync(
        string databaseKey,
        ReadScope scope,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include,
        IReadOnlyList<string>? select,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await ExecuteGetDocumentCatalogAsync(scope, collectionName, id, include, select, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<GetDocumentOutcome> ExecuteGetDocumentCatalogAsync(
        ReadScope scope,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include,
        IReadOnlyList<string>? select,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled))
        {
            return new CollectionNotFound(collectionName);
        }

        var projection = ResolveProjection(compiled, compiled.Schema, select, include, catalog.Schemas);
        if (projection is not null)
        {
            var projected = await FetchSingleProjectedAsync(scope.Conn, scope.Tx, compiled, projection, id, cancellationToken).ConfigureAwait(false);
            var hydratedProjected = projected switch
            {
                DocumentNotFound nf => nf,
                StorageFailure f => f,
                StoredDocument doc => await HydrateSingleAsync(scope, compiled.Schema, doc, include, catalog.Schemas, catalog, cancellationToken).ConfigureAwait(false),
            };
            return projection.NeedsPostSelectFilter ? ProjectSingle(hydratedProjected, select, include) : hydratedProjected;
        }

        var fetched = await FetchSingleAsync(scope.Conn, scope.Tx, compiled, id, cancellationToken).ConfigureAwait(false);
        var hydrated = fetched switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument doc => await HydrateSingleAsync(scope, compiled.Schema, doc, include, catalog.Schemas, catalog, cancellationToken).ConfigureAwait(false),
        };
        return ProjectSingle(hydrated, select, include);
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
            StoredDocument doc => await HydrateSingleAsync(scope, schema, doc, include, schemas, catalog: null, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<GetDocumentOutcome> HydrateSingleAsync(
        ReadScope scope,
        CollectionDefinition schema,
        StoredDocument doc,
        IReadOnlyList<IncludeSpec>? include,
        Dictionary<string, CollectionDefinition> schemas,
        CompiledSchemaCatalog? catalog,
        CancellationToken cancellationToken)
    {
        if (include is null || include.Count == 0)
        {
            return doc;
        }
        var expanded = await HydrateIncludesAsync(scope, schema, [doc], include, schemas, cancellationToken, catalog).ConfigureAwait(false);
        return expanded switch
        {
            IReadOnlyList<StoredDocument> list => list[0],
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private async ValueTask<QueryDocumentsOutcome> LoadAndQueryAsync(
        string databaseKey,
        ReadScope scope,
        string collectionName,
        QueryRequest request,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await ExecuteQueryCatalogAsync(scope, collectionName, request, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private readonly record struct QueryPlan(
        CollectionDefinition Schema,
        CompiledCollection? Compiled,
        CompiledWhere Where,
        IReadOnlyList<SortKey> Keys,
        CursorPredicate? Cursor);

    private readonly record struct PagedRows(List<StoredDocument> Docs, object?[]? LastKeys);

    private readonly union FetchPagedOutcome(PagedRows, StorageFailure);

    private static ValueTask<QueryDocumentsOutcome> ExecuteQueryAsync(
        ReadScope scope,
        string collectionName,
        QueryRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken) =>
        ExecuteQueryCoreAsync(scope, collectionName, request, schemas, compiled: null, cancellationToken);

    private static ValueTask<QueryDocumentsOutcome> ExecuteQueryCatalogAsync(
        ReadScope scope,
        string collectionName,
        QueryRequest request,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled))
        {
            return ValueTask.FromResult<QueryDocumentsOutcome>(new CollectionNotFound(collectionName));
        }

        return ExecuteQueryCoreAsync(scope, collectionName, request, catalog.Schemas, compiled, cancellationToken);
    }

    private static async ValueTask<QueryDocumentsOutcome> ExecuteQueryCoreAsync(
        ReadScope scope,
        string collectionName,
        QueryRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CompiledCollection? compiled,
        CancellationToken cancellationToken)
    {
        CollectionDefinition schema;
        if (compiled is not null)
        {
            schema = compiled.Schema;
        }
        else if (!schemas.TryGetValue(collectionName, out schema!))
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
                CursorPredicate predicate => predicate,
                QueryCompileError => null,
            };
        }

        var plan = new QueryPlan(schema, compiled, where, keys, cursor);
        return await FetchQueryRowsAsync(scope, plan, request, schemas, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<QueryDocumentsOutcome> FetchQueryRowsAsync(
        ReadScope scope,
        QueryPlan plan,
        QueryRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var schema = plan.Schema;
        var table = plan.Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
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

        var projection = ResolveProjection(plan.Compiled, schema, request.Select, request.Include, schemas);
        var selectCols = projection is not null
            ? DocumentCodec.BuildProjectedSelectColumns(projection, "t0")
            : plan.Compiled?.SelectColumnsT0 ?? DocumentCodec.BuildSelectColumns(schema, "t0");
        var keyOrdinal = projection is not null
            ? projection.SelectColumnCount
            : plan.Compiled?.SelectColumnCount ?? DocumentCodec.SelectColumnCount(schema);
        var keyCols = QueryCompiler.KeyColumnsSql(plan.Keys);
        var keyCount = plan.Keys.Count;
        var sql = $"SELECT {selectCols}, {keyCols} FROM {table} t0 WHERE {predicate} ORDER BY {QueryCompiler.OrderBySql(plan.Keys)} LIMIT @_limit OFFSET @_offset;";

        var fetched = ExecutePagedQuery(scope, sql, queryParams, schema, projection, request.Limit, keyOrdinal, keyCount, cancellationToken);
        if (fetched is StorageFailure fetchFailure)
        {
            return fetchFailure;
        }

        var paged = fetched switch
        {
            PagedRows p => p,
            StorageFailure => new PagedRows([], null),
        };

        long total = -1;
        if (request.IncludeTotal)
        {
            var canDeriveTotal = request.Cursor is null
                && ((request.Offset == 0 && paged.Docs.Count < request.Limit)
                    || (request.Offset > 0 && paged.Docs.Count > 0 && paged.Docs.Count < request.Limit));
            if (canDeriveTotal)
            {
                total = request.Offset + paged.Docs.Count;
            }
            else
            {
                var countOutcome = await SqliteAdapter.ScalarAsync(
                    scope.Conn,
                    scope.Tx,
                    $"SELECT COUNT(*) FROM {table} t0 WHERE {plan.Where.Sql};",
                    plan.Where.Parameters,
                    cancellationToken).ConfigureAwait(false);
                switch (countOutcome)
                {
                    case SqliteScalarValue sv:
                        total = ToInt64(sv.Value);
                        break;
                    case SqliteBusy b:
                        return StorageFailure.Busy(b.Detail);
                    case SqliteStorageFailure f:
                        return new StorageFailure(f.Detail);
                    case SqliteUniqueViolation u:
                        return new StorageFailure(u.Detail);
                    case SqliteForeignKeyViolation fk:
                        return new StorageFailure(fk.Detail);
                    case SqliteConstraintViolation c:
                        return new StorageFailure(c.Detail);
                }
            }
        }

        var alreadyProjected = projection is not null && !projection.NeedsPostSelectFilter;
        return await FinalizeQueryRowsAsync(scope, plan, paged, request, total, alreadyProjected, schemas, cancellationToken).ConfigureAwait(false);
    }

    private static FetchPagedOutcome ExecutePagedQuery(
        ReadScope scope,
        string sql,
        List<(string Name, object? Value)> parameters,
        CollectionDefinition schema,
        ProjectedSelectPlan? projection,
        int limit,
        int keyOrdinal,
        int keyCount,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr)
        {
            return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, parameters);
            var rc = DocumentCodec.ReadRowsBatchRaw(
                schema,
                projection,
                stmt,
                limit,
                captureKeysAtCount: limit,
                keyOrdinal,
                keyCount,
                totalOrdinal: null,
                out var docs,
                out var lastKeys,
                out _);

            if (rc != raw.SQLITE_DONE)
            {
                return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
            }

            healthy = true;
            return new PagedRows(docs, lastKeys);
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private static async ValueTask<QueryDocumentsOutcome> FinalizeQueryRowsAsync(
        ReadScope scope,
        QueryPlan plan,
        PagedRows paged,
        QueryRequest request,
        long total,
        bool alreadyProjected,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var nextCursor = paged.LastKeys is not null
            ? QueryCompiler.EncodeCursor(plan.Keys, paged.LastKeys)
            : null;

        if (request.Include is { Count: > 0 } includes && paged.Docs.Count > 0)
        {
            var hydrated = await HydrateIncludesAsync(scope, plan.Schema, paged.Docs, includes, schemas, cancellationToken).ConfigureAwait(false);
            return hydrated switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(alreadyProjected ? expanded : ProjectSelect(expanded, request.Select, includes), total, request.Limit, request.Offset, nextCursor),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }

        var items = alreadyProjected ? paged.Docs : ProjectSelect(paged.Docs, request.Select, request.Include);
        return new QueryResponse(items, total, request.Limit, request.Offset, nextCursor);
    }

    internal static ProjectedSelectPlan? ResolveProjection(
        CompiledCollection? compiled,
        CollectionDefinition schema,
        IReadOnlyList<string>? select,
        IReadOnlyList<IncludeSpec>? includes,
        Dictionary<string, CollectionDefinition>? schemas)
    {
        if (select is not { Count: > 0 })
        {
            return null;
        }

        var wanted = new HashSet<string>(select, StringComparer.Ordinal);
        var needsPostFilter = false;
        if (includes is { Count: > 0 })
        {
            if (schemas is null)
            {
                return null;
            }

            for (var i = 0; i < includes.Count; i++)
            {
                var relOutcome = QueryCompiler.ResolveRelation(schema, includes[i].Relation, schemas);
                if (relOutcome is not ResolvedRelation rel)
                {
                    return null;
                }

                var rootField = rel.LocalField;
                var dot = rootField.IndexOf('.');
                if (dot > 0)
                {
                    rootField = rootField[..dot];
                }
                if (rootField is not ("id" or "createdAt" or "updatedAt") && wanted.Add(rootField))
                {
                    needsPostFilter = true;
                }
            }
        }

        if (schema.Mode == CollectionMode.Schemaless)
        {
            wanted.Remove("id");
            wanted.Remove("createdAt");
            wanted.Remove("updatedAt");
            return new ProjectedSelectPlan(CollectionMode.Schemaless, [], IncludeExtra: false, ExtraWhitelist: wanted, NeedsPostSelectFilter: needsPostFilter);
        }

        var typedFields = new List<FieldDefinition>(Math.Min(schema.Fields.Count, wanted.Count));
        if (schema.Mode == CollectionMode.Schema)
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                if (wanted.Contains(schema.Fields[i].Name))
                {
                    typedFields.Add(schema.Fields[i]);
                }
            }

            return new ProjectedSelectPlan(CollectionMode.Schema, typedFields, IncludeExtra: false, ExtraWhitelist: null, NeedsPostSelectFilter: needsPostFilter);
        }

        HashSet<string>? extraKeys = null;
        if (compiled is not null)
        {
            foreach (var name in wanted)
            {
                if (name is "id" or "createdAt" or "updatedAt")
                {
                    continue;
                }
                if (compiled.FieldMap.TryGetValue(name, out var field))
                {
                    typedFields.Add(field);
                }
                else
                {
                    (extraKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
                }
            }
        }
        else
        {
            var matched = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var field = schema.Fields[i];
                if (wanted.Contains(field.Name))
                {
                    typedFields.Add(field);
                    matched.Add(field.Name);
                }
            }

            foreach (var name in wanted)
            {
                if (name is "id" or "createdAt" or "updatedAt" || matched.Contains(name))
                {
                    continue;
                }
                (extraKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
            }
        }

        return new ProjectedSelectPlan(
            CollectionMode.Hybrid,
            typedFields,
            IncludeExtra: extraKeys is { Count: > 0 },
            ExtraWhitelist: extraKeys,
            NeedsPostSelectFilter: needsPostFilter);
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

        var allowed = new HashSet<string>(select.Count + (includes?.Count ?? 0), StringComparer.Ordinal);
        for (var i = 0; i < select.Count; i++)
        {
            allowed.Add(select[i]);
        }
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
