using System.Text;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct FtsQuery(string Expression, int Tokens);

    private static async ValueTask<QueryDocumentsOutcome> LoadAndSearchAsync(
        ReadScope scope,
        string collectionName,
        SearchRequest request,
        string ftsQuery,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            Dictionary<string, CollectionDefinition> schemas => await ExecuteSearchAsync(scope, collectionName, request, ftsQuery, schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> ExecuteSearchAsync(
        ReadScope scope,
        string collectionName,
        SearchRequest request,
        string ftsQuery,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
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
            CompiledWhere where => await CountSearchAsync(
                scope,
                new SearchPlan(schema, ftsQuery, request.Where is null ? null : where),
                request,
                schemas,
                cancellationToken).ConfigureAwait(false),
        };
    }

    private readonly record struct SearchPlan(CollectionDefinition Schema, string FtsQuery, CompiledWhere? Where)
    {
        public string Fts => Identifiers.Quote(Identifiers.FtsTable(Schema.Name));

        public string Source =>
            $"{Fts} f INNER JOIN {Identifiers.Quote(Identifiers.CollectionTable(Schema.Name))} t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id";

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

    private static async ValueTask<QueryDocumentsOutcome> CountSearchAsync(
        ReadScope scope,
        SearchPlan plan,
        SearchRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!request.IncludeTotal)
        {
            return await FetchSearchRowsAsync(scope, plan, request, -1, schemas, cancellationToken).ConfigureAwait(false);
        }

        var countOutcome = await SqliteAdapter.ScalarAsync(
            scope.Conn,
            scope.Tx,
            $"SELECT COUNT(*) FROM {plan.Source} WHERE {plan.Predicate};",
            plan.Parameters(0),
            cancellationToken).ConfigureAwait(false);

        return countOutcome switch
        {
            SqliteScalarValue sv => await FetchSearchRowsAsync(scope, plan, request, ToInt64(sv.Value), schemas, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> FetchSearchRowsAsync(
        ReadScope scope,
        SearchPlan plan,
        SearchRequest request,
        long total,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var schema = plan.Schema;
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var parameters = plan.Parameters(2);
        parameters.Add(("@_limit", request.Limit));
        parameters.Add(("@_offset", request.Offset));

        var sql = $"""
            SELECT {selectCols}
            FROM {plan.Source}
            WHERE {plan.Predicate}
            ORDER BY bm25({plan.Fts}) ASC, t0.id ASC
            LIMIT @_limit OFFSET @_offset;
            """;
        var rowsOutcome = await SqliteAdapter.QueryAsync(
            scope.Conn,
            scope.Tx,
            sql,
            parameters,
            reader => DocumentCodec.ReadRow(schema, reader),
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<StoredDocument> rows => await FinalizeSearchRowsAsync(scope, schema, rows, request, total, schemas, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> FinalizeSearchRowsAsync(
        ReadScope scope,
        CollectionDefinition schema,
        IReadOnlyList<StoredDocument> rows,
        SearchRequest request,
        long total,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (request.Include is { Count: > 0 } includes && rows.Count > 0)
        {
            var hydrated = await HydrateIncludesAsync(scope, schema, rows, includes, schemas, depth: 0, cancellationToken).ConfigureAwait(false);
            return hydrated switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(ProjectSelect(expanded, request.Select, includes), total, request.Limit, request.Offset),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }

        return new QueryResponse(ProjectSelect(rows, request.Select, request.Include), total, request.Limit, request.Offset);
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
