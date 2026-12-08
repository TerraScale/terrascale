using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record DocumentVersion(string DocumentId, long Hlc, string OriginNode);

public readonly union DocumentVersionsOutcome(IReadOnlyList<DocumentVersion>, DatabaseNotLocal, StorageFailure);

public sealed partial class DocumentEngine
{
    public const int MaxDocumentVersionsPerRead = QueryLimits.MaxInValues;

    public async ValueTask<DocumentVersionsOutcome> ReadDocumentVersionsAsync(
        string databaseKey,
        string collection,
        IReadOnlyList<string> documentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentNullException.ThrowIfNull(documentIds);
        if (documentIds.Count == 0)
        {
            return Array.Empty<DocumentVersion>();
        }

        if (documentIds.Count > MaxDocumentVersionsPerRead)
        {
            return new StorageFailure($"At most {MaxDocumentVersionsPerRead} document versions can be read at once; got {documentIds.Count}.");
        }

        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunReadDocumentVersionsAsync(conn, collection, documentIds, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DocumentVersionsOutcome> RunReadDocumentVersionsAsync(
        SqliteConnection conn,
        string collection,
        IReadOnlyList<string> documentIds,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var parameters = new List<(string Name, object? Value)>(documentIds.Count + 1) { ("@collection", collection) };
            var names = new string[documentIds.Count];
            for (var i = 0; i < documentIds.Count; i++)
            {
                names[i] = $"@id{i}";
                parameters.Add((names[i], documentIds[i]));
            }

            var rows = await SqliteAdapter.QueryAsync(
                conn,
                null,
                $"SELECT doc_id, hlc, origin_node FROM _ts_doc_versions WHERE collection = @collection AND deleted = 0 AND doc_id IN ({string.Join(", ", names)});",
                parameters,
                static reader => new DocumentVersion(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<DocumentVersion> versions => (DocumentVersionsOutcome)versions,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }
}
