using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string FtsRowidLinkedMetaKey = "fts_rowid_linked";

    private static async ValueTask<StorageFailure?> RunMigrationsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var superseded = await EnsureColumnAsync(conn, ReplicationSchema.SupersededColumnCountSql, ReplicationSchema.AddSupersededColumnSql, cancellationToken).ConfigureAwait(false);
        if (superseded is { } supersededFailure)
        {
            return supersededFailure;
        }

        var versions = await EnsureColumnAsync(conn, ReplicationSchema.CollectionVersionColumnCountSql, ReplicationSchema.AddCollectionVersionColumnsSql, cancellationToken).ConfigureAwait(false);
        if (versions is { } versionsFailure)
        {
            return versionsFailure;
        }

        return await RelinkFtsRowidsAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<StorageFailure?> EnsureColumnAsync(SqliteConnection conn, string countSql, string alterSql, CancellationToken cancellationToken)
    {
        var present = await SqliteAdapter.ScalarAsync(conn, transaction: null, countSql, [], cancellationToken).ConfigureAwait(false);
        return present switch
        {
            SqliteScalarValue { Value: long count } when count > 0 => null,
            SqliteScalarValue => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, transaction: null, alterSql, [], cancellationToken).ConfigureAwait(false)),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<StorageFailure?> RelinkFtsRowidsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var marker = await ReadMetaLongAsync(conn, null, FtsRowidLinkedMetaKey, cancellationToken).ConfigureAwait(false);
        var linked = marker switch
        {
            long value => value == 1,
            StorageFailure => false,
        };
        if (linked)
        {
            return null;
        }

        var names = await SqliteAdapter.QueryAsync(conn, transaction: null, "SELECT name FROM _ts_collections;", [], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
        var collections = names switch
        {
            IReadOnlyList<string> found => found,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (collections is null)
        {
            return new StorageFailure("Collection catalog could not be read for the FTS rowid migration.");
        }

        await using var tx = conn.BeginTransaction();
        for (var i = 0; i < collections.Count; i++)
        {
            if (!Identifiers.IsValidName(collections[i]))
            {
                continue;
            }

            var relinked = await SqliteAdapter.ExecuteAsync(conn, tx, BuildFtsRelinkSql(collections[i]), [], cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(relinked) is { } failure)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failure;
            }
        }

        var stamped = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "INSERT INTO _ts_meta (key, value) VALUES (@key, '1') ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            [("@key", FtsRowidLinkedMetaKey)],
            cancellationToken).ConfigureAwait(false);
        if (MapReplicationWriteFailure(stamped) is { } stampFailure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return stampFailure;
        }

        return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
    }

    private static string BuildFtsRelinkSql(string collection)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collection));
        var fts = Identifiers.Quote(Identifiers.FtsTable(collection));
        var relink = Identifiers.Quote($"{Identifiers.FtsTable(collection)}__relink");
        return $"""
            {SchemaCompiler.BuildCreateFtsSql(collection)}
            DROP TABLE IF EXISTS {relink};
            CREATE VIRTUAL TABLE {relink} USING fts5(doc_id UNINDEXED, content);
            INSERT INTO {relink} (rowid, doc_id, content)
                SELECT t.rowid, f.doc_id, f.content FROM {fts} f INNER JOIN {table} t ON t.id = f.doc_id GROUP BY t.rowid;
            DROP TABLE {fts};
            ALTER TABLE {relink} RENAME TO {Identifiers.FtsTable(collection)};
            """;
    }
}
