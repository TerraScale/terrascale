using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct RestoreOriginNode(string NodeId);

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
                "SELECT value FROM _ts_meta WHERE key = @key LIMIT 1;",
                [("@key", RestoredByNodeMetaKey)],
                static reader => reader.GetString(0),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<string> found when found.Count > 0 && found[0] is { Length: > 0 } origin => new RestoreOriginNode(origin),
                IReadOnlyList<string> => new RestoreOriginUnknown(),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }
}
