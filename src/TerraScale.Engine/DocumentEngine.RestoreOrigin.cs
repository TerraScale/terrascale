using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct RestoreOriginNode(string NodeId, long RestoredHlc);

public readonly record struct RestoreOriginUnknown;

public readonly union RestoreOriginOutcome(RestoreOriginNode, RestoreOriginUnknown, StorageFailure);

public sealed partial class DocumentEngine
{
    public async ValueTask<RestoreOriginOutcome> GetRestoreOriginNodeAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ReadRestoreOriginAsync(conn, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal => new RestoreOriginUnknown(),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<RestoreOriginOutcome> ReadRestoreOriginAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT value, COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @restored), 0) FROM _ts_meta WHERE key = @key LIMIT 1;",
                [("@key", RestoredByNodeMetaKey), ("@restored", RestoredHlcMetaKey)],
                static reader => new RestoreOriginNode(reader.GetString(0), reader.GetInt64(1)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<RestoreOriginNode> found when found.Count > 0 && found[0].NodeId.Length > 0 => found[0],
                IReadOnlyList<RestoreOriginNode> => new RestoreOriginUnknown(),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }
}
