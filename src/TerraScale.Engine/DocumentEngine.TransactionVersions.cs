using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record TransactionVersions(IReadOnlyList<DocumentVersion> Versions);

public readonly union TransactionVersionsOutcome(TransactionVersions, StorageFailure);

public sealed partial class DocumentEngine
{
    public async ValueTask<TransactionVersionsOutcome> CaptureTransactionVersionsAsync(
        string databaseKey, TransactionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var opened = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            Microsoft.Data.Sqlite.SqliteConnection conn => await RunReadAsync<TransactionVersionsOutcome>(conn,
                scope => ReadTransactionVersionsAsync(scope, request), static failure => failure, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new TransactionVersions([.. request.Operations.Select(static _ => new DocumentVersion(0, string.Empty))]),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<TransactionVersionsOutcome> ReadTransactionVersionsAsync(ReadScope scope, TransactionRequest request)
    {
        var rows = new string[request.Operations.Count];
        var parameters = new List<(string Name, object? Value)>(rows.Length * 2);
        for (var i = 0; i < rows.Length; i++)
        {
            rows[i] = $"({i}, @c{i}, @id{i})";
            parameters.Add(($"@c{i}", request.Operations[i].Collection));
            parameters.Add(($"@id{i}", request.Operations[i].Id));
        }

        var versions = await SqliteAdapter.QueryAsync(scope.Conn, scope.Tx,
            $"""
            WITH targets(idx, collection, doc_id) AS (VALUES {string.Join(", ", rows)})
            SELECT coalesce(v.hlc, 0), coalesce(v.origin_node, '')
            FROM targets t LEFT JOIN _ts_doc_versions v ON v.collection = t.collection AND v.doc_id = t.doc_id
            ORDER BY t.idx;
            """, parameters, static reader => new DocumentVersion(reader.GetInt64(0), reader.GetString(1)), scope.Token).ConfigureAwait(false);
        return versions switch
        {
            IReadOnlyList<DocumentVersion> found => new TransactionVersions(found),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
