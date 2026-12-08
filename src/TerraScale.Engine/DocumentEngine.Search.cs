using System.Text;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct FtsQuery(string Expression, int Tokens);

    private async ValueTask<QueryDocumentsOutcome> LoadAndSearchAsync(
        string databaseKey,
        ReadScope scope,
        string collectionName,
        SearchRequest request,
        string ftsQuery,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await ExecuteSearchCatalogAsync(scope, collectionName, request, ftsQuery, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private static ValueTask<QueryDocumentsOutcome> ExecuteSearchCatalogAsync(
        ReadScope scope,
        string collectionName,
        SearchRequest request,
        string ftsQuery,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled))
        {
            return ValueTask.FromResult<QueryDocumentsOutcome>(new CollectionNotFound(collectionName));
        }

        return ExecuteSearchCoreAsync(scope, collectionName, request, ftsQuery, catalog.Schemas, compiled, cancellationToken);
    }

    private static ValueTask<QueryDocumentsOutcome> ExecuteSearchAsync(
        ReadScope scope,
        string collectionName,
        SearchRequest request,
        string ftsQuery,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken) =>
        ExecuteSearchCoreAsync(scope, collectionName, request, ftsQuery, schemas, compiled: null, cancellationToken);

    private static async ValueTask<QueryDocumentsOutcome> ExecuteSearchCoreAsync(
        ReadScope scope,
        string collectionName,
        SearchRequest request,
        string ftsQuery,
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

        if (ftsQuery.Length == 0)
        {
            return new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset);
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        return whereOutcome switch
        {
            QueryCompileError error => new EngineValidationFailure(error.Message),
            CompiledWhere where => await FetchSearchRowsAsync(
                scope,
                new SearchPlan(schema, compiled, ftsQuery, request.Where is null ? null : where),
                request,
                schemas,
                cancellationToken).ConfigureAwait(false),
        };
    }

    private readonly record struct SearchPlan(CollectionDefinition Schema, CompiledCollection? Compiled, string FtsQuery, CompiledWhere? Where)
    {
        public string Fts => Compiled?.QuotedFtsTable ?? Identifiers.Quote(Identifiers.FtsTable(Schema.Name));

        public string Source =>
            $"{Fts} f INNER JOIN {Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(Schema.Name))} t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id";

        public string Predicate => Where is { } where ? $"{Fts} MATCH @_fts AND ({where.Sql})" : $"{Fts} MATCH @_fts";

        public List<(string Name, object? Value)> Parameters(int extra)
        {
            var parameters = new List<(string Name, object? Value)>((Where?.Parameters.Count ?? 0) + extra + 1) { ("@_fts", FtsQuery) };
            if (Where is { } where)
            {
                parameters.AddRange(where.Parameters);
            }

            return parameters;
        }
    }

    private readonly record struct SearchRowsBatch(List<StoredDocument> Rows, long Total);

    private readonly union FetchSearchOutcome(SearchRowsBatch, StorageFailure);

    private static async ValueTask<QueryDocumentsOutcome> FetchSearchRowsAsync(
        ReadScope scope,
        SearchPlan plan,
        SearchRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var schema = plan.Schema;
        var projection = ResolveProjection(plan.Compiled, schema, request.Select, request.Include, schemas);
        var selectCols = projection is not null
            ? DocumentCodec.BuildProjectedSelectColumns(projection, "t0")
            : plan.Compiled?.SelectColumnsT0 ?? DocumentCodec.BuildSelectColumns(schema, "t0");
        var totalOrdinal = request.IncludeTotal
            ? (int?)(projection is not null
                ? projection.SelectColumnCount
                : plan.Compiled?.SelectColumnCount ?? DocumentCodec.SelectColumnCount(schema))
            : null;
        var parameters = plan.Parameters(2);
        parameters.Add(("@_limit", request.Limit));
        parameters.Add(("@_offset", request.Offset));

        var table = plan.Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var sql = request.IncludeTotal
            ? $"""
                WITH _ts_m AS (
                    SELECT t0.rowid AS _rid, f.rank AS _rank, COUNT(*) OVER() AS _total
                    FROM {plan.Source}
                    WHERE {plan.Predicate}
                    ORDER BY f.rank ASC, t0.id ASC
                    LIMIT @_limit OFFSET @_offset
                )
                SELECT {selectCols}, _ts_m._total
                FROM _ts_m
                INNER JOIN {table} t0 ON t0.rowid = _ts_m._rid
                ORDER BY _ts_m._rank ASC, t0.id ASC;
                """
            : $"""
                WITH _ts_m AS (
                    SELECT t0.rowid AS _rid, f.rank AS _rank
                    FROM {plan.Source}
                    WHERE {plan.Predicate}
                    ORDER BY f.rank ASC, t0.id ASC
                    LIMIT @_limit OFFSET @_offset
                )
                SELECT {selectCols}
                FROM _ts_m
                INNER JOIN {table} t0 ON t0.rowid = _ts_m._rid
                ORDER BY _ts_m._rank ASC, t0.id ASC;
                """;

        var fetched = ExecuteSearchBatch(scope, sql, parameters, schema, projection, request.Limit, totalOrdinal, cancellationToken);
        if (fetched is StorageFailure fetchFailure)
        {
            return fetchFailure;
        }

        var batch = fetched switch
        {
            SearchRowsBatch b => b,
            StorageFailure => new SearchRowsBatch([], -1),
        };
        var rows = batch.Rows;

        long total = -1;
        if (request.IncludeTotal)
        {
            if (rows.Count > 0)
            {
                total = batch.Total;
            }
            else if (request.Offset == 0)
            {
                total = 0;
            }
            else
            {
                var countOutcome = await SqliteAdapter.ScalarAsync(
                    scope.Conn,
                    scope.Tx,
                    $"SELECT COUNT(*) FROM {plan.Source} WHERE {plan.Predicate};",
                    plan.Parameters(0),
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
        return await FinalizeSearchRowsAsync(scope, schema, rows, request, total, alreadyProjected, schemas, cancellationToken).ConfigureAwait(false);
    }

    private static FetchSearchOutcome ExecuteSearchBatch(
        ReadScope scope,
        string sql,
        List<(string Name, object? Value)> parameters,
        CollectionDefinition schema,
        ProjectedSelectPlan? projection,
        int limit,
        int? totalOrdinal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        if (SqliteRaw.Prepare(db, sql, out var stmt) is { } prepErr)
        {
            return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        try
        {
            SqliteRaw.BindNamedParameters(stmt, parameters);
            var rc = DocumentCodec.ReadRowsBatchRaw(
                schema,
                projection,
                stmt,
                limit,
                captureKeysAtCount: -1,
                keyOrdinal: 0,
                keyCount: 0,
                totalOrdinal,
                out var rows,
                out _,
                out var total);

            if (rc != raw.SQLITE_DONE)
            {
                return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
            }

            return new SearchRowsBatch(rows, total);
        }
        finally
        {
            stmt.Dispose();
        }
    }

    private static async ValueTask<QueryDocumentsOutcome> FinalizeSearchRowsAsync(
        ReadScope scope,
        CollectionDefinition schema,
        List<StoredDocument> rows,
        SearchRequest request,
        long total,
        bool alreadyProjected,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (request.Include is { Count: > 0 } includes && rows.Count > 0)
        {
            var hydrated = await HydrateIncludesAsync(scope, schema, rows, includes, schemas, cancellationToken).ConfigureAwait(false);
            return hydrated switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(alreadyProjected ? expanded : ProjectSelect(expanded, request.Select, includes), total, request.Limit, request.Offset),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }

        var items = alreadyProjected ? rows : ProjectSelect(rows, request.Select, request.Include);
        return new QueryResponse(items, total, request.Limit, request.Offset);
    }

    private static FtsQuery BuildSafeFtsQuery(string raw)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                tokens.Add($"\"{current}\"*");
                current.Clear();
            }
        }
        if (current.Length > 0)
        {
            tokens.Add($"\"{current}\"*");
        }
        return new FtsQuery(string.Join(" AND ", tokens), tokens.Count);
    }
}
