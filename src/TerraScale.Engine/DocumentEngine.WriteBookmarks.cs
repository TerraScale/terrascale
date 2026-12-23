using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<CausalBookmark?> FindWriteBookmarkAsync(
        string databaseKey,
        string collectionName,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (!IsDatabaseOpLogPersistenceEnabled(databaseKey)
            || await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not SqliteConnection conn)
        {
            return null;
        }

        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT seq, hlc FROM _ts_oplog WHERE collection = @collection AND doc_id = @id AND origin_node = @origin ORDER BY hlc DESC LIMIT 1;",
                [("@collection", collectionName), ("@id", documentId), ("@origin", nodeId)],
                static reader => new OpLogStats(reader.GetInt64(0), reader.GetInt64(1)),
                cancellationToken).ConfigureAwait(false);
            return rows is IReadOnlyList<OpLogStats> { Count: > 0 } found
                ? new CausalBookmark(nodeId, found[0].LastSeq, found[0].MaxHlc)
                : null;
        }
    }
}
