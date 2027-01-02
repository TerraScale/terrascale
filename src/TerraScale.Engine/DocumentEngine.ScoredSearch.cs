using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string ScoreSql = "(m.hits + (-m.r) / (1.0 - m.r))";

    private readonly record struct FtsQuery(string Expression, int Tokens);

    private readonly record struct NeedsFtsMaterialization;

    private readonly union SearchAttemptOutcome(QueryDocumentsOutcome, NeedsFtsMaterialization);

    private readonly record struct FtsMaterialized;

    private readonly union EnsureFtsOutcome(FtsMaterialized, CollectionNotFound, StorageFailure);

    private readonly record struct SearchHit(string Id, double Score);

    private readonly record struct ScoredPage(IReadOnlyList<SearchHit> Hits, long Total);

    private readonly record struct RankedHits(List<SearchHit> Hits, long Matched);

    private readonly union SearchHitsOutcome(RankedHits, StorageFailure);

    private readonly union MatchingIdsOutcome(HashSet<string>, StorageFailure);

    private readonly union ScoredPageOutcome(ScoredPage, StorageFailure);

    private readonly union HybridVectorOutcome(IReadOnlyList<VectorSearchHit>, CollectionNotFound, EngineValidationFailure, StorageFailure);

    private readonly record struct ScoredSearch(
        SearchRequest Request, CollectionDefinition Schema, CompiledCollection? Compiled, CompiledWhere? Where, IReadOnlyList<string> Words)
    {
        public string Table => Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(Schema.Name));

        public string Fts => Compiled?.QuotedFtsTable ?? Identifiers.Quote(Identifiers.FtsTable(Schema.Name));

        public string Expression => string.Join(Request.Match == SearchMatch.Any ? " OR " : " AND ", Words);
    }

    private static List<string> SearchWords(SearchRequest request)
    {
        var words = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (TryReadSearchToken(request.Query, ref index, out var token))
        {
            var word = token.ToString();
            if (!seen.Add(word)) { continue; }
            var forms = request.Languages is { Count: > 0 } languages ? WordForms.Expand(word, languages) : [];
            if (forms.Count == 0) { words.Add($"\"{word}\"*"); continue; }
            var group = new StringBuilder("(\"").Append(word).Append("\"*");
            foreach (var form in forms) { group.Append(" OR \"").Append(form).Append('"'); }
            words.Add(group.Append(')').ToString());
        }
        return words;
    }

    private static string? ValidateScoredSearch(SearchRequest request)
    {
        if (request.IdsOnly && (request.Select is { Count: > 0 } || request.Include is { Count: > 0 })) { return "idsOnly cannot be combined with select or include."; }
        if (request.Languages is { Count: > 0 } languages && languages.Distinct().Count() != languages.Count) { return "languages must not repeat a language."; }
        if (request.Vector is not { } vector) { return null; }
        return request.Offset + (long)request.Limit > SearchLimits.HybridDepth
            ? $"With vector, offset plus limit may be at most {SearchLimits.HybridDepth}."
            : ValidateVectorRequest(new VectorSearchRequest(vector.Field, vector.Vector));
    }

    private async ValueTask<QueryDocumentsOutcome> ScoredSearchAsync(
        string databaseKey, string collectionName, SearchRequest request, string ftsQuery, CancellationToken cancellationToken)
    {
        if (request.Vector is not { } vector)
        {
            return await SearchSlowAsync(databaseKey, collectionName, request, ftsQuery, singleStatement: false, vectorHits: null, cancellationToken).ConfigureAwait(false);
        }

        var outcome = await VectorSearchCoreAsync(
            databaseKey, collectionName, new VectorSearchRequest(vector.Field, vector.Vector, request.Where, SearchLimits.HybridDepth), cancellationToken).ConfigureAwait(false);
        HybridVectorOutcome hits = outcome switch
        {
            VectorSearchResult result => new HybridVectorOutcome(result.Response.Items),
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => invalid,
            VectorSearchBudgetExceeded exceeded => new EngineValidationFailure(exceeded.Message),
            StorageFailure failure => failure,
        };
        return hits switch
        {
            IReadOnlyList<VectorSearchHit> found => await SearchSlowAsync(databaseKey, collectionName, request, ftsQuery, singleStatement: false, found, cancellationToken).ConfigureAwait(false),
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => invalid,
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> ExecuteScoredSearchAsync(
        ReadScope scope, SearchRequest request, Dictionary<string, CollectionDefinition> schemas, CollectionDefinition schema,
        CompiledCollection? compiled, CompiledSchemaCatalog? catalog, IReadOnlyList<VectorSearchHit>? vectorHits, bool skipTextFts, CancellationToken cancellationToken)
    {
        var compiledWhere = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0", compiled: compiled);
        if (compiledWhere is QueryCompileError error) { return new EngineValidationFailure(error.Message); }
        CompiledWhere? where = compiledWhere switch { CompiledWhere value when request.Where is not null => value, CompiledWhere => null, QueryCompileError => null };
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        var state = SqliteAdapter.GetPooledHandleState(db);
        var search = new ScoredSearch(request, schema, compiled, where, SearchWords(request));
        var paged = vectorHits is null
            ? (skipTextFts ? new ScoredPage([], request.IncludeTotal ? 0 : -1) : RankText(db, state, search))
            : RankHybrid(db, state, search, vectorHits, skipTextFts);
        if (paged is StorageFailure failure) { return failure; }
        var page = paged switch { ScoredPage value => value, StorageFailure => default };
        if (request.IdsOnly)
        {
            return new QueryResponse([.. page.Hits.Select(static hit => StoredDocument.Hit(hit.Id, hit.Score))], page.Total, request.Limit, request.Offset);
        }

        var fetched = FetchHits(db, state, search, page.Hits, schemas, out var projected);
        if (fetched is StorageFailure fetchFailure) { return fetchFailure; }
        var rows = fetched switch { List<StoredDocument> list => list, StorageFailure => [] };
        var finished = await FinalizeSearchRowsAsync(scope, schema, rows, request, page.Total, projected, schemas, catalog, cancellationToken).ConfigureAwait(false);
        return finished is QueryResponse response ? WithScores(response, page.Hits) : finished;
    }

    private static QueryResponse WithScores(QueryResponse response, IReadOnlyList<SearchHit> hits)
    {
        var scores = hits.ToDictionary(static hit => hit.Id, static hit => hit.Score, StringComparer.Ordinal);
        return response with { Items = [.. response.Items.Select(item => item with { Score = scores[item.Id] })] };
    }

    private static ScoredPageOutcome RankText(sqlite3 db, RawHandleState? state, ScoredSearch search)
    {
        var request = search.Request;
        if (search.Words.Count == 0 || !(search.Compiled?.HasSearchableFields ?? FtsIndex.HasSearchableFields(search.Schema))) { return new ScoredPage([], request.IncludeTotal ? 0 : -1); }
        var ranked = ReadTextHits(db, state, search, request.Limit, request.Offset);
        if (ranked is StorageFailure failure) { return failure; }
        var (hits, matched) = ranked switch { RankedHits value => value, StorageFailure => new RankedHits([], -1) };
        long total = -1;
        if (request.IncludeTotal)
        {
            if (matched >= 0) { total = matched; }
            else if (hits.Count < request.Limit && (request.Offset == 0 || hits.Count > 0)) { total = (long)request.Offset + hits.Count; }
            else
            {
                var plan = new SearchPlan(search.Schema, search.Compiled, search.Expression, search.Where);
                if (!TryExecuteScalarInt64NamedRaw(db, state, $"SELECT COUNT(*) FROM {plan.Source} WHERE {plan.Predicate};", plan.Parameters(0), out total, out var countFailure)) { return countFailure; }
            }
        }
        return new ScoredPage(hits, total);
    }

    private static SearchHitsOutcome ReadTextHits(sqlite3 db, RawHandleState? state, ScoredSearch search, int limit, int offset)
    {
        var parameters = new List<(string Name, object? Value)>(search.Words.Count + 5);
        parameters.Add(("@_limit", limit));
        parameters.Add(("@_offset", offset));
        if (search.Where is { } filter) { parameters.AddRange(filter.Parameters); }
        var countsMatches = search.Request.Match == SearchMatch.Any && search.Words.Count > 1;
        var sql = countsMatches ? AnyWordSql(search, parameters, offset + limit - 1L) : SingleMatchSql(search, parameters);
        var opened = RawStatement.Open(db, state, sql);
        if (opened is StorageFailure failure) { return failure; }
        using var rows = opened switch { RawStatement value => value, StorageFailure => null };
        rows!.Bind(parameters);
        var hits = new List<SearchHit>(Math.Min(limit, 256));
        var matched = -1L;
        int rc;
        while ((rc = rows.Step()) == raw.SQLITE_ROW)
        {
            hits.Add(new SearchHit(Encoding.UTF8.GetString(rows.Bytes(0)), rows.Double(1)));
            if (countsMatches && search.Request.IncludeTotal) { matched = rows.Int64(2); }
        }
        return rc == raw.SQLITE_DONE ? new RankedHits(hits, matched) : new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private const string RankOrder = "ORDER BY m.hits DESC, m.r ASC, m.rid ASC";

    private static string SingleMatchSql(ScoredSearch search, List<(string Name, object? Value)> parameters)
    {
        parameters.Add(("@_fts", search.Expression));
        var matches = $"SELECT rowid AS rid, {search.Words.Count} AS hits, rank AS r FROM {search.Fts} WHERE {search.Fts} MATCH @_fts";
        return search.Where is { } where
            ? $"SELECT t0.id, {ScoreSql} FROM ({matches}) m INNER JOIN {search.Table} t0 ON t0.rowid = m.rid WHERE ({where.Sql}) {RankOrder} LIMIT @_limit OFFSET @_offset;"
            : $"SELECT t0.id, {ScoreSql} FROM (SELECT * FROM ({matches}) m {RankOrder} LIMIT @_limit OFFSET @_offset) m INNER JOIN {search.Table} t0 ON t0.rowid = m.rid {RankOrder};";
    }

    private static string AnyWordSql(ScoredSearch search, List<(string Name, object? Value)> parameters, long lastRow)
    {
        var words = search.Words.Count;
        var found = new string[words];
        var ranked = new string[words];
        for (var i = 0; i < words; i++)
        {
            parameters.Add(($"@_w{i}", search.Words[i]));
            found[i] = $"SELECT rowid AS rid FROM {search.Fts} WHERE {search.Fts} MATCH @_w{i}";
            ranked[i] = $"SELECT rowid AS rid, rank AS r FROM {search.Fts} WHERE {search.Fts} MATCH @_w{i} AND +rowid IN (SELECT rid FROM _s_top)";
        }

        parameters.Add(("@_last", lastRow));
        var counted = $"SELECT rid, COUNT(*) AS hits FROM ({string.Join(" UNION ALL ", found)}) GROUP BY rid";
        if (search.Where is { } where)
        {
            counted = $"SELECT c.rid, c.hits FROM ({counted}) c INNER JOIN {search.Table} t0 ON t0.rowid = c.rid WHERE ({where.Sql})";
        }

        var total = search.Request.IncludeTotal ? "(SELECT COUNT(*) FROM _s_all)" : "-1";
        return $"""
            WITH _s_all(rid, hits) AS MATERIALIZED ({counted}),
            _s_top(rid, hits) AS MATERIALIZED (
                SELECT rid, hits FROM _s_all WHERE hits >= COALESCE((SELECT hits FROM _s_all ORDER BY hits DESC LIMIT 1 OFFSET @_last), 0)),
            _s_ranked(rid, hits, r) AS (
                SELECT p.rid, p.hits, SUM(w.r) FROM ({string.Join(" UNION ALL ", ranked)}) w INNER JOIN _s_top p ON p.rid = w.rid GROUP BY p.rid)
            SELECT t0.id, {ScoreSql}, {total}
            FROM (SELECT * FROM _s_ranked m {RankOrder} LIMIT @_limit OFFSET @_offset) m INNER JOIN {search.Table} t0 ON t0.rowid = m.rid {RankOrder};
            """;
    }

    private static ScoredPageOutcome RankHybrid(sqlite3 db, RawHandleState? state, ScoredSearch search, IReadOnlyList<VectorSearchHit> vectorHits, bool skipTextFts)
    {
        var request = search.Request;
        var ranked = skipTextFts || search.Words.Count == 0 || !(search.Compiled?.HasSearchableFields ?? FtsIndex.HasSearchableFields(search.Schema))
            ? new RankedHits([], 0)
            : ReadTextHits(db, state, search, SearchLimits.HybridDepth, 0);
        if (ranked is StorageFailure failure) { return failure; }
        var text = ranked switch { RankedHits value => value.Hits, StorageFailure => [] };
        var current = ReadMatchingIds(db, state, search, vectorHits);
        if (current is StorageFailure staleFailure) { return staleFailure; }
        var present = current switch { HashSet<string> found => found, StorageFailure => [] };
        var scores = new Dictionary<string, double>(text.Count + vectorHits.Count, StringComparer.Ordinal);
        for (var i = 0; i < text.Count; i++) { scores[text[i].Id] = 1d / (SearchLimits.RankOffset + i + 1); }
        var rank = 0;
        for (var i = 0; i < vectorHits.Count; i++)
        {
            var id = vectorHits[i].Id;
            if (!present.Contains(id)) { continue; }
            rank++;
            scores[id] = scores.GetValueOrDefault(id) + (1d / (SearchLimits.RankOffset + rank));
        }
        var page = scores
            .OrderByDescending(static entry => entry.Value)
            .ThenBy(static entry => entry.Key, StringComparer.Ordinal)
            .Skip(request.Offset)
            .Take(request.Limit)
            .Select(static entry => new SearchHit(entry.Key, entry.Value))
            .ToArray();
        return new ScoredPage(page, -1);
    }

    private static MatchingIdsOutcome ReadMatchingIds(sqlite3 db, RawHandleState? state, ScoredSearch search, IReadOnlyList<VectorSearchHit> hits)
    {
        var filter = search.Where is { } where ? $" AND ({where.Sql})" : string.Empty;
        var opened = RawStatement.Open(db, state, $"SELECT t0.id FROM {search.Table} t0 WHERE t0.id IN (SELECT value FROM json_each(@_ids)){filter};");
        if (opened is StorageFailure failure) { return failure; }
        using var rows = opened switch { RawStatement value => value, StorageFailure => null };
        rows!.Bind([("@_ids", JsonSerializer.Serialize(hits.Select(static hit => hit.Id), EngineJson.Options)), .. search.Where?.Parameters ?? []]);
        var found = new HashSet<string>(hits.Count, StringComparer.Ordinal);
        int rc;
        while ((rc = rows.Step()) == raw.SQLITE_ROW) { found.Add(Encoding.UTF8.GetString(rows.Bytes(0))); }
        return rc == raw.SQLITE_DONE ? found : new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private static FetchSearchOutcome FetchHits(
        sqlite3 db, RawHandleState? state, ScoredSearch search, IReadOnlyList<SearchHit> hits, Dictionary<string, CollectionDefinition> schemas, out bool projected)
    {
        var projection = ResolveProjection(search.Compiled, search.Schema, search.Request.Select, search.Request.Include, schemas);
        projected = projection is not null && !projection.NeedsPostSelectFilter;
        if (hits.Count == 0) { return new List<StoredDocument>(); }
        var columns = projection is not null ? DocumentCodec.BuildProjectedSelectColumns(projection, "t0") : search.Compiled?.SelectColumnsT0 ?? DocumentCodec.BuildSelectColumns(search.Schema, "t0");
        var sql = $"SELECT {columns} FROM {search.Table} t0 WHERE t0.id IN (SELECT value FROM json_each(@_ids));";
        if (SqliteRaw.RentStatement(db, state, sql, out var lease) is { } prepareError) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepareError)); }
        var healthy = false;
        try
        {
            SqliteRaw.BindNamedParameters(lease.Stmt!, lease.StmtPtr, [("@_ids", JsonSerializer.Serialize(hits.Select(static hit => hit.Id), EngineJson.Options))]);
            var rc = DocumentCodec.ReadRowsBatchRaw(search.Schema, search.Compiled, projection, lease.Stmt!, lease.StmtPtr, hits.Count, -1, 0, 0, null, out var rows, out _, out _, useFastStep: state is { HasProgressHandler: false });
            if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
            healthy = true;
            var byId = rows.ToDictionary(static row => row.Id, StringComparer.Ordinal);
            var ordered = new List<StoredDocument>(hits.Count);
            foreach (var hit in hits) { if (byId.TryGetValue(hit.Id, out var row)) { ordered.Add(row); } }
            return ordered;
        }
        finally { lease.Return(healthy); }
    }

    private async ValueTask<QueryDocumentsOutcome> MaterializeAndSearchAsync(
        string databaseKey,
        string collectionName,
        SearchRequest request,
        string ftsQuery,
        bool singleStatement,
        IReadOnlyList<VectorSearchHit>? vectorHits,
        CancellationToken cancellationToken)
    {
        var materialized = await EnsureFtsTableMaterializedAsync(databaseKey, collectionName, cancellationToken).ConfigureAwait(false);
        return materialized switch
        {
            FtsMaterialized => await SearchSlowAsync(databaseKey, collectionName, request, ftsQuery, singleStatement, vectorHits, cancellationToken, allowMaterialize: false).ConfigureAwait(false),
            CollectionNotFound missing => missing,
            StorageFailure failure => failure,
        };
    }

    private async ValueTask<EnsureFtsOutcome> EnsureFtsTableMaterializedAsync(
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        _hot.Peek(databaseKey)?.ReleaseLive();
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await MaterializeFtsLockedAsync(conn, databaseKey, collectionName, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<EnsureFtsOutcome> MaterializeFtsLockedAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure loadFailure)
            {
                return loadFailure;
            }

            var schemas = loaded switch { Dictionary<string, CollectionDefinition> map => map, StorageFailure => null! };
            if (!schemas.TryGetValue(collectionName, out var schema))
            {
                return new CollectionNotFound(collectionName);
            }

            if (!CompiledCollection.CanSearchSchema(schema))
            {
                return new FtsMaterialized();
            }

            var existingMode = await FtsIndex.DetectModeAsync(conn, tx: null, collectionName, cancellationToken).ConfigureAwait(false);
            switch (existingMode)
            {
                case FtsTableMode.None:
                    break;
                case FtsTableMode:
                    InvalidateMaterializedCatalog(databaseKey, conn.DataSource);
                    return new FtsMaterialized();
                case SqliteBusy b:
                    return StorageFailure.Busy(b.Detail);
                case SqliteStorageFailure f:
                    return new StorageFailure(f.Detail);
            }

            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
            {
                return refused;
            }

            await using var tx = opened;
            var insideMode = await FtsIndex.DetectModeAsync(conn, tx, collectionName, cancellationToken).ConfigureAwait(false);
            switch (insideMode)
            {
                case FtsTableMode.None:
                    break;
                case FtsTableMode:
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    InvalidateMaterializedCatalog(databaseKey, conn.DataSource);
                    return new FtsMaterialized();
                case SqliteBusy b:
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return StorageFailure.Busy(b.Detail);
                case SqliteStorageFailure f:
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new StorageFailure(f.Detail);
            }

            var created = await RunWriteStepsAsync(
                [
                    () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateFtsSql(collectionName, CompactStorageEnabled), [], cancellationToken),
                    () => FtsIndex.ReindexAsync(conn, tx, schema, cancellationToken, freshTable: true),
                ],
                0).ConfigureAwait(false);
            if (created is not int)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return MapMaterializeWriteFailure(created);
            }

            var committed = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            if (committed is not int)
            {
                return MapMaterializeWriteFailure(committed);
            }

            InvalidateMaterializedCatalog(databaseKey, conn.DataSource);
            return new FtsMaterialized();
        }
    }

    private void InvalidateMaterializedCatalog(string databaseKey, string databasePath)
    {
        InvalidateCatalog(databaseKey);
        SchemaCatalogCache.Evict(databasePath);
        SchemaCatalogCache.Evict(databaseKey);
    }

    private static StorageFailure MapMaterializeWriteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new StorageFailure("Unexpected write outcome."),
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    internal static ProjectedSelectPlan? ResolveProjection(
        CompiledCollection? compiled, CollectionDefinition schema, IReadOnlyList<string>? select,
        IReadOnlyList<IncludeSpec>? includes, Dictionary<string, CollectionDefinition>? schemas)
    {
        if (select is not { Count: > 0 }) { return null; }
        var wanted = new HashSet<string>(select, StringComparer.Ordinal);
        var needsPostFilter = false;
        if (includes is { Count: > 0 })
        {
            if (schemas is null) { return null; }
            for (var i = 0; i < includes.Count; i++)
            {
                if (QueryCompiler.ResolveRelation(schema, includes[i].Relation, schemas) is not ResolvedRelation rel) { return null; }
                var rootField = rel.LocalField;
                var dot = rootField.IndexOf('.', StringComparison.Ordinal);
                if (dot > 0) { rootField = rootField[..dot]; }
                if (rootField is not ("id" or "createdAt" or "updatedAt") && wanted.Add(rootField)) { needsPostFilter = true; }
            }
        }
        if (schema.Mode == CollectionMode.Schemaless)
        {
            wanted.Remove("id"); wanted.Remove("createdAt"); wanted.Remove("updatedAt");
            return new ProjectedSelectPlan(CollectionMode.Schemaless, [], IncludeExtra: false, ExtraWhitelist: wanted, NeedsPostSelectFilter: needsPostFilter);
        }
        var typedFields = new List<FieldDefinition>(Math.Min(schema.Fields.Count, wanted.Count));
        if (schema.Mode == CollectionMode.Schema)
        {
            for (var i = 0; i < schema.Fields.Count; i++) { if (wanted.Contains(schema.Fields[i].Name)) { typedFields.Add(schema.Fields[i]); } }
            return new ProjectedSelectPlan(CollectionMode.Schema, typedFields, IncludeExtra: false, ExtraWhitelist: null, NeedsPostSelectFilter: needsPostFilter);
        }
        HashSet<string>? extraKeys = null;
        if (compiled is not null)
        {
            foreach (var name in wanted)
            {
                if (name is "id" or "createdAt" or "updatedAt") { continue; }
                if (compiled.FieldMap.TryGetValue(name, out var field)) { typedFields.Add(field); }
                else { (extraKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(name); }
            }
        }
        else
        {
            var matched = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < schema.Fields.Count; i++) { var field = schema.Fields[i]; if (wanted.Contains(field.Name)) { typedFields.Add(field); matched.Add(field.Name); } }
            foreach (var name in wanted) { if (name is "id" or "createdAt" or "updatedAt" || matched.Contains(name)) { continue; } (extraKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(name); }
        }
        return new ProjectedSelectPlan(CollectionMode.Hybrid, typedFields, IncludeExtra: extraKeys is { Count: > 0 }, ExtraWhitelist: extraKeys, NeedsPostSelectFilter: needsPostFilter);
    }

    private static IReadOnlyList<StoredDocument> ProjectSelect(IReadOnlyList<StoredDocument> items, IReadOnlyList<string>? select, IReadOnlyList<IncludeSpec>? includes)
    {
        if (select is not { Count: > 0 }) { return items; }
        var allowed = new HashSet<string>(select.Count + (includes?.Count ?? 0), StringComparer.Ordinal);
        for (var i = 0; i < select.Count; i++) { allowed.Add(select[i]); }
        if (includes is not null) { for (var i = 0; i < includes.Count; i++) { allowed.Add(IncludePropertyName(includes[i])); } }
        var projected = new StoredDocument[items.Count];
        for (var i = 0; i < items.Count; i++) { projected[i] = DocumentCodec.ApplySelect(items[i], allowed); }
        return projected;
    }

    private static long ToInt64(object? value) => value switch
    {
        null => 0L,
        long l => l,
        _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static bool TryReadSearchToken(string raw, ref int index, out ReadOnlySpan<char> token)
    {
        while (index < raw.Length && !char.IsLetterOrDigit(raw, index)) { index++; }
        var start = index;
        while (index < raw.Length && char.IsLetterOrDigit(raw, index))
        {
            index += char.IsHighSurrogate(raw[index]) ? 2 : 1;
        }
        token = raw.AsSpan(start, index - start);
        return !token.IsEmpty;
    }

    private static bool TryBuildSafeFtsQueryUtf8(string raw, Span<byte> dest, out int written, out int tokens)
    {
        written = 0;
        tokens = 0;
        var i = 0;
        var pos = 0;
        var tokenCount = 0;
        while (TryReadSearchToken(raw, ref i, out var token))
        {
            tokenCount++;
            if (tokenCount > QueryLimits.MaxSearchTokens) { tokens = tokenCount; return true; }
            if (tokenCount > 1)
            {
                if (dest.Length - pos < 6) { return false; }
                " AND \""u8.CopyTo(dest.Slice(pos));
                pos += 6;
            }
            else
            {
                if (dest.Length - pos < 1) { return false; }
                dest[pos++] = (byte)'"';
            }
            var status = Utf8.FromUtf16(token, dest.Slice(pos), out _, out var bytesWritten, replaceInvalidSequences: true);
            if (status != OperationStatus.Done) { return false; }
            pos += bytesWritten;
            if (dest.Length - pos < 2) { return false; }
            dest[pos++] = (byte)'"';
            dest[pos++] = (byte)'*';
        }
        written = pos;
        tokens = tokenCount;
        return true;
    }

    private static FtsQuery BuildSafeFtsQuery(string raw)
    {
        var i = 0;
        if (!TryReadSearchToken(raw, ref i, out var first)) { return new FtsQuery(string.Empty, 0); }
        if (!TryReadSearchToken(raw, ref i, out var token)) { return new FtsQuery(string.Concat("\"", first, "\"*"), 1); }
        var sb = new StringBuilder(raw.Length + 16).Append('"').Append(first).Append("\"*");
        var tokenCount = 1;
        do { sb.Append(" AND \"").Append(token).Append("\"*"); tokenCount++; }
        while (TryReadSearchToken(raw, ref i, out token));
        return new FtsQuery(sb.ToString(), tokenCount);
    }
}
