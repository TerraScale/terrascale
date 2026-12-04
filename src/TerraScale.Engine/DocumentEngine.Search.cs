using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static async ValueTask<QueryDocumentsOutcome> RunSearchAsync(
        SqliteConnection conn,
        string collectionName,
        SearchRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await ExecuteInReadSnapshotAsync(
                    conn,
                    () => ExecuteSearchAsync(conn, collectionName, request, schemas, cancellationToken),
                    static detail => new StorageFailure(detail),
                    cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<QueryDocumentsOutcome> ExecuteSearchAsync(
        SqliteConnection conn,
        string collectionName,
        SearchRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var ftsQuery = BuildSafeFtsQuery(request.Query);
        if (ftsQuery.Length == 0)
        {
            return new QueryResponse([], 0, request.Limit, request.Offset);
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));

        var countOutcome = await SqliteAdapter.ScalarAsync(
            conn,
            transaction: null,
            $"SELECT COUNT(*) FROM {fts} f INNER JOIN {table} t0 ON t0.id = f.doc_id WHERE {fts} MATCH @q;",
            [("@q", ftsQuery)],
            cancellationToken).ConfigureAwait(false);

        return countOutcome switch
        {
            SqliteScalarValue sv => await FetchSearchRowsAsync(conn, schema, request, ftsQuery, ToInt64(sv.Value), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> FetchSearchRowsAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        SearchRequest request,
        string ftsQuery,
        long total,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");

        var sql = $"SELECT {selectCols} FROM {fts} f INNER JOIN {table} t0 ON t0.id = f.doc_id WHERE {fts} MATCH @q ORDER BY bm25({fts}) LIMIT @limit OFFSET @offset;";
        var rowsOutcome = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            sql,
            [("@q", ftsQuery), ("@limit", request.Limit), ("@offset", request.Offset)],
            reader => DocumentCodec.ReadRow(schema, reader),
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<StoredDocument> rows => new QueryResponse(rows, total, request.Limit, request.Offset),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static string BuildSafeFtsQuery(string raw)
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
        return string.Join(" AND ", tokens);
    }
}
