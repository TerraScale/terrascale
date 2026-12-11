using System.Buffers;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxSearchLimit = 200;

    private const int MaxSelectFields = 256;

    private static readonly string SearchTokensExceededMessage = $"Search query may contain at most {QueryLimits.MaxSearchTokens} terms.";

    private readonly record struct FtsQuery(string Expression, int Tokens);

    public ValueTask<QueryDocumentsOutcome> SearchAsync(
        string databaseKey, string collectionName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure("Search query cannot be empty.")); }
        if (ValidateSearchRequest(collectionName, request) is { } invalid) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure(invalid)); }

        var ftsQuery = BuildSafeFtsQuery(request.Query);
        if (ftsQuery.Tokens > QueryLimits.MaxSearchTokens) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure(SearchTokensExceededMessage)); }

        var singleStatement = request.Include is not { Count: > 0 } && (!request.IncludeTotal || request.Offset == 0);
        if (singleStatement && !cancellationToken.IsCancellationRequested)
        {
            if (!cancellationToken.CanBeCanceled && TryRentFastRawHandle(databaseKey, out var rawHot))
            {
                using (rawHot)
                {
                    if (rawHot.Slot.Catalog is { } fastCatalog && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout))
                    {
                        try
                        {
                            var result = ExecuteSearchHotSync(rawHot.Handle, rawHot.State, fastCatalog, collectionName, request, ftsQuery.Expression);
                            return ValueTask.FromResult<QueryDocumentsOutcome>(EndFastDeadline(rawHot.State) ? StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout) : result);
                        }
                        finally { rawHot.State.SetDeadline(0); }
                    }
                }
            }
            if (TryRentHotConnection(databaseKey, out var hot)) { return SearchWithHotAsync(hot, databaseKey, collectionName, request, ftsQuery.Expression, cancellationToken); }
        }

        return SearchSlowAsync(databaseKey, collectionName, request, ftsQuery.Expression, singleStatement, cancellationToken);
    }

    public ValueTask<DirectJsonReadOutcome> WriteSearchJsonAsync(
        string databaseKey, string collectionName, SearchRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken = default)
    {
        if (request is null) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure("Search query cannot be empty.")); }
        if (ValidateSearchRequest(collectionName, request) is { } invalid) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(invalid)); }

        var ftsQuery = BuildSafeFtsQuery(request.Query);
        if (ftsQuery.Tokens > QueryLimits.MaxSearchTokens) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(SearchTokensExceededMessage)); }

        if (request.Where is null
            && !request.IncludeTotal
            && request.Select is not { Count: > 0 }
            && request.Include is not { Count: > 0 }
            && !cancellationToken.CanBeCanceled
            && !cancellationToken.IsCancellationRequested
            && TryRentFastRawHandle(databaseKey, out var rawHot))
        {
            using (rawHot)
            {
                if (rawHot.Slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new CollectionNotFound(collectionName)); }
                    if (ftsQuery.Expression.Length == 0) { return ValueTask.FromResult(WriteQueryResponseDirectOutcome(destination, new QueryResponse([], -1, request.Limit, request.Offset))); }
                    if (fastCompiled.Schema.Mode != CollectionMode.Schemaless
                        && fastCompiled.Schema.Fields.Count > 0
                        && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout))
                    {
                        try
                        {
                            var direct = WriteSearchNoWhereFastJsonSync(rawHot.Handle, rawHot.State, fastCompiled, ftsQuery.Expression, request.Limit, request.Offset, destination);
                            return ValueTask.FromResult<DirectJsonReadOutcome>(EndFastDeadline(rawHot.State) ? StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout) : direct);
                        }
                        finally { rawHot.State.SetDeadline(0); }
                    }
                }
            }
        }

        return WriteSearchJsonFallbackAsync(databaseKey, collectionName, request, destination, cancellationToken);
    }

    private async ValueTask<DirectJsonReadOutcome> WriteSearchJsonFallbackAsync(
        string databaseKey, string collectionName, SearchRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        var outcome = await SearchAsync(databaseKey, collectionName, request, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            QueryResponse resp => WriteQueryResponseDirectOutcome(destination, resp),
            CollectionNotFound nf => nf,
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static DirectJsonReadOutcome WriteSearchNoWhereFastJsonSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, string ftsQuery, int limit, int offset, IBufferWriter<byte> destination)
    {
        var sql = offset == 0 ? compiled.SearchNoWhereZeroOffsetPositionalSql : compiled.SearchNoWherePositionalSql;
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }

        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            int rc;
            int itemCount;
            if (pStmt != 0 || NativeSqlite.IsAvailable)
            {
                var added = false;
                try
                {
                    if (pStmt == 0) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                    NativeSqlite.BindText(pStmt, 1, ftsQuery);
                    NativeSqlite.BindInt64(pStmt, 2, limit);
                    if (offset != 0) { NativeSqlite.BindInt64(pStmt, 3, offset); }
                    rc = DocumentCodec.WriteRowsBatchDirectUtf8(
                        compiled, stmt, pStmt, limit, offset, captureKeysAtCount: -1, keyOrdinal: 0, keyCount: 0,
                        keyColumnOrdinals: null, cursorPrefixUtf8: null, destination, out itemCount);
                    if (rc == raw.SQLITE_DONE) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                }
                finally { if (added) { stmt.DangerousRelease(); } }
            }
            else
            {
                raw.sqlite3_bind_text(stmt, 1, ftsQuery);
                raw.sqlite3_bind_int64(stmt, 2, limit);
                if (offset != 0) { raw.sqlite3_bind_int64(stmt, 3, offset); }
                rc = DocumentCodec.WriteRowsBatchDirectUtf8(
                    compiled, stmt, 0, limit, offset, captureKeysAtCount: -1, keyOrdinal: 0, keyCount: 0,
                    keyColumnOrdinals: null, cursorPrefixUtf8: null, destination, out itemCount);
            }

            if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
            healthy = true;
            return new DirectJsonWritten(itemCount);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private async ValueTask<QueryDocumentsOutcome> SearchWithHotAsync(
        HotConnLease hot, string databaseKey, string collectionName, SearchRequest request, string ftsQuery, CancellationToken cancellationToken)
    {
        using (hot)
        {
            return await WithinDeadlineAsync<QueryDocumentsOutcome>(
                hot.Connection, SqliteAdapter.ReadCommandTimeout,
                token => LoadAndSearchAsync(databaseKey, new ReadScope(hot.Connection, null, token), collectionName, request, ftsQuery, token),
                static budget => StorageFailure.TimedOut(budget), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<QueryDocumentsOutcome> SearchSlowAsync(
        string databaseKey, string collectionName, SearchRequest request, string ftsQuery, bool singleStatement, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn when singleStatement => await RunSingleReadAsync<QueryDocumentsOutcome>(
                conn, scope => LoadAndSearchAsync(databaseKey, scope, collectionName, request, ftsQuery, scope.Token), static failure => failure, useDeadline: true, cancellationToken).ConfigureAwait(false),
            SqliteConnection conn => await RunReadAsync<QueryDocumentsOutcome>(
                conn, scope => LoadAndSearchAsync(databaseKey, scope, collectionName, request, ftsQuery, scope.Token), static failure => failure, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static QueryDocumentsOutcome ExecuteSearchHotSync(
        sqlite3 db, RawHandleState state, CompiledSchemaCatalog catalog, string collectionName, SearchRequest request, string ftsQuery)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
        if (ftsQuery.Length == 0) { return new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset); }
        if (request.Where is null && !request.IncludeTotal && request.Select is not { Count: > 0 } && request.Include is not { Count: > 0 })
        {
            return ExecuteSearchNoWhereFastSync(db, state, compiled, ftsQuery, request.Limit, request.Offset);
        }

        var schema = compiled.Schema;
        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, catalog.Schemas, "t0");
        if (whereOutcome is QueryCompileError error) { return new EngineValidationFailure(error.Message); }
        var where = whereOutcome switch { CompiledWhere w => w, QueryCompileError => default };
        var plan = new SearchPlan(schema, compiled, ftsQuery, request.Where is null ? null : where);
        var fetched = ExecuteSearchPlanRaw(db, state, plan, request, catalog.Schemas, out var projection);
        if (fetched is StorageFailure fetchFailure) { return fetchFailure; }
        var batch = fetched switch { SearchRowsBatch b => b, StorageFailure => new SearchRowsBatch([], -1) };
        var rows = batch.Rows;
        var total = request.IncludeTotal ? (rows.Count > 0 ? batch.Total : 0L) : -1L;
        var alreadyProjected = projection is not null && !projection.NeedsPostSelectFilter;
        var items = alreadyProjected ? rows : ProjectSelect(rows, request.Select, request.Include);
        return new QueryResponse(items, total, request.Limit, request.Offset);
    }

    private static QueryDocumentsOutcome ExecuteSearchNoWhereFastSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, string ftsQuery, int limit, int offset)
    {
        var sql = offset == 0 ? compiled.SearchNoWhereZeroOffsetPositionalSql : compiled.SearchNoWherePositionalSql;
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }

        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            int rc;
            List<StoredDocument> rows;
            if (pStmt != 0 || NativeSqlite.IsAvailable)
            {
                var added = false;
                try
                {
                    if (pStmt == 0) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                    NativeSqlite.BindText(pStmt, 1, ftsQuery);
                    NativeSqlite.BindInt64(pStmt, 2, limit);
                    if (offset != 0) { NativeSqlite.BindInt64(pStmt, 3, offset); }
                    rc = DocumentCodec.ReadRowsBatchRaw(
                        compiled.Schema, compiled, plan: null, stmt, pStmt, limit,
                        captureKeysAtCount: -1, keyOrdinal: 0, keyCount: 0, totalOrdinal: null,
                        out rows, out _, out _);
                    if (rc == raw.SQLITE_DONE) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                }
                finally { if (added) { stmt.DangerousRelease(); } }
            }
            else
            {
                raw.sqlite3_bind_text(stmt, 1, ftsQuery);
                raw.sqlite3_bind_int64(stmt, 2, limit);
                if (offset != 0) { raw.sqlite3_bind_int64(stmt, 3, offset); }
                rc = DocumentCodec.ReadRowsBatchRaw(
                    compiled.Schema, compiled, plan: null, stmt, limit,
                    captureKeysAtCount: -1, keyOrdinal: 0, keyCount: 0, totalOrdinal: null,
                    out rows, out _, out _);
            }

            if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
            healthy = true;
            return new QueryResponse(rows, -1, limit, offset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static string? ValidateSearchRequest(string collectionName, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Query)) { return "Search query cannot be empty."; }
        if (request.Query.Length > QueryLimits.MaxSearchQueryLength) { return $"Search query may be at most {QueryLimits.MaxSearchQueryLength} characters."; }
        if (request.Limit is < 1 or > MaxSearchLimit) { return $"Search limit must be between 1 and {MaxSearchLimit}."; }
        if (request.Offset < 0) { return "Search offset must be non-negative."; }
        if (string.IsNullOrWhiteSpace(collectionName)) { return "Collection name is required."; }
        return ValidateSelect(request.Select) ?? ValidateIncludes(request.Include);
    }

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

        if (compiled is not null
            && request.Where is null
            && !request.IncludeTotal
            && request.Select is not { Count: > 0 }
            && request.Include is not { Count: > 0 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var db = SqliteRaw.GetHandle(scope.Conn);
            return ExecuteSearchNoWhereFastSync(db, SqliteAdapter.GetPooledHandleState(db), compiled, ftsQuery, request.Limit, request.Offset);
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
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        var fetched = ExecuteSearchPlanRaw(db, SqliteAdapter.GetPooledHandleState(db), plan, request, schemas, out var projection);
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
        return await FinalizeSearchRowsAsync(scope, plan.Schema, rows, request, total, alreadyProjected, schemas, cancellationToken).ConfigureAwait(false);
    }

    private static FetchSearchOutcome ExecuteSearchPlanRaw(
        sqlite3 db,
        RawHandleState? state,
        SearchPlan plan,
        SearchRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        out ProjectedSelectPlan? projection)
    {
        var schema = plan.Schema;
        projection = ResolveProjection(plan.Compiled, schema, request.Select, request.Include, schemas);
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
                    ORDER BY f.rank ASC
                    LIMIT @_limit OFFSET @_offset
                )
                SELECT {selectCols}, _ts_m._total
                FROM _ts_m
                INNER JOIN {table} t0 ON t0.rowid = _ts_m._rid
                ORDER BY _ts_m._rank ASC, _ts_m._rid ASC;
                """
            : $"SELECT {selectCols} FROM {plan.Source} WHERE {plan.Predicate} ORDER BY f.rank ASC LIMIT @_limit OFFSET @_offset;";

        if (SqliteRaw.RentStatement(db, state, sql, out var lease) is { } prepErr)
        {
            return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, parameters);
            var rc = DocumentCodec.ReadRowsBatchRaw(
                schema, plan.Compiled, projection, stmt, lease.StmtPtr, request.Limit,
                captureKeysAtCount: -1, keyOrdinal: 0, keyCount: 0, totalOrdinal,
                out var rows, out _, out var total);

            if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
            healthy = true;
            return new SearchRowsBatch(rows, total);
        }
        finally { lease.Return(healthy); }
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
        var len = raw.Length;
        if (len == 0) { return new FtsQuery(string.Empty, 0); }

        var i = 0;
        while (i < len && !char.IsLetterOrDigit(raw[i])) { i++; }
        if (i == len) { return new FtsQuery(string.Empty, 0); }

        var firstStart = i;
        while (i < len && char.IsLetterOrDigit(raw[i])) { i++; }
        var firstEnd = i;
        while (i < len && !char.IsLetterOrDigit(raw[i])) { i++; }
        if (i == len) { return new FtsQuery(string.Concat("\"", raw.AsSpan(firstStart, firstEnd - firstStart), "\"*"), 1); }

        var sb = new StringBuilder(len + 16);
        sb.Append('"').Append(raw, firstStart, firstEnd - firstStart).Append("\"*");
        var tokenCount = 1;
        while (i < len)
        {
            var start = i;
            while (i < len && char.IsLetterOrDigit(raw[i])) { i++; }
            sb.Append(" AND \"").Append(raw, start, i - start).Append("\"*");
            tokenCount++;
            while (i < len && !char.IsLetterOrDigit(raw[i])) { i++; }
        }
        return new FtsQuery(sb.ToString(), tokenCount);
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

    private static long ToInt64(object? value) => value switch
    {
        null => 0L,
        long l => l,
        _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
    };
}
