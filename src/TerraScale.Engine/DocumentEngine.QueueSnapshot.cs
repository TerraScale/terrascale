using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string QueueSnapshotMetadataSql = $"""
        CREATE TABLE _ts_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        INSERT INTO _ts_meta SELECT key, value FROM source._ts_meta
        WHERE key IN ('{RestoreEpochMetaKey}', '{RestoredHlcMetaKey}', '{QueueStore.LinesSinceMetaKey}', '{QueueCompactedThroughMetaKey}');
        CREATE TABLE _ts_peer_cursors AS SELECT peer_node, last_seq FROM source._ts_peer_cursors;
        CREATE TABLE _ts_origin_watermarks AS SELECT origin_node, max_hlc FROM source._ts_origin_watermarks;
        CREATE TABLE _ts_deferred_ops AS SELECT op_id FROM source._ts_deferred_ops;
        CREATE UNIQUE INDEX deferred_id ON _ts_deferred_ops(op_id);
        CREATE TABLE _ts_dead_letters AS SELECT op_id FROM source._ts_dead_letters;
        CREATE TABLE _ts_oplog AS
        WITH q_sup AS MATERIALIZED (
            SELECT op_id, origin_node, hlc, kind, superseded, payload,
                   ts_json(payload) AS decoded
            FROM source._ts_oplog
            WHERE collection = 'ts_queues' AND kind = '{OpLogKinds.Queue}' AND superseded <> 0
        ),
        q_named AS MATERIALIZED (
            SELECT op_id, origin_node, hlc, kind, superseded, payload,
                   CASE WHEN typeof(decoded) = 'text' AND json_valid(decoded) THEN json_extract(decoded, '$.settings.name') END AS queue_name
            FROM q_sup
        )
        SELECT op_id, origin_node, hlc, kind, superseded, payload
        FROM source._ts_oplog WHERE collection = 'ts_queues' AND kind = '{OpLogKinds.Queue}' AND superseded = 0
        UNION ALL
        SELECT op_id, origin_node, MAX(hlc) AS hlc, kind, 1 AS superseded,
            json_object('settings', json_object('name', queue_name)) AS payload
        FROM q_named
        WHERE queue_name IS NOT NULL
        GROUP BY origin_node, queue_name
        UNION ALL
        SELECT op_id, origin_node, hlc, kind, superseded, payload
        FROM q_named
        WHERE queue_name IS NULL
        UNION ALL
        SELECT op_id, origin_node, hlc, kind, superseded, '' FROM source._ts_oplog
        WHERE seq = (SELECT seq FROM source._ts_oplog ORDER BY hlc DESC LIMIT 1) AND kind <> '{OpLogKinds.Queue}';
        CREATE UNIQUE INDEX queue_op_id ON _ts_oplog(op_id);
        """;

    private static readonly string[] QueueSnapshotTables =
    [
        "_ts_queues", "_ts_jobs", "_ts_job_keys", "_ts_queue_topics", "_ts_queue_origins",
        "_ts_queue_lines", "_ts_queue_copied", "_ts_job_tombstones", "_ts_dicts",
    ];

    public async ValueTask<ExportSnapshotOutcome> ExportQueueSnapshotAsync(string databaseKey, string path, CancellationToken cancellationToken)
    {
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection source)
        {
            return opened switch
            {
                DatabaseNotLocal => new SnapshotNotFound(databaseKey),
                SqliteBusy busy => StorageFailure.Busy(busy.Detail),
                SqliteStorageFailure failure => new StorageFailure(failure.Detail),
                SqliteConnection => new StorageFailure("Cannot open the queue source."),
            };
        }

        await using (source)
        {
            try
            {
                _ = NativeFunctions.AreRegistered;
                var settings = new SqliteConnectionStringBuilder { DataSource = new Uri(Path.GetFullPath(path)).AbsoluteUri, Pooling = false };
                await using var conn = new SqliteConnection(settings.ToString());
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                if (conn.Handle is { IsInvalid: false, IsClosed: false } exportHandle && !SqliteAdapter.RegisterCodecs(exportHandle))
                {
                    return new StorageFailure("Replication codec unavailable.");
                }
                var configured = await SqliteAdapter.ExecuteAsync(conn, null,
                    "PRAGMA synchronous = OFF;", [], cancellationToken).ConfigureAwait(false);
                if (MapReplicationWriteFailure(configured) is { } configurationFailure)
                {
                    return configurationFailure;
                }

                var attached = await SqliteAdapter.ExecuteAsync(conn, null,
                    "ATTACH DATABASE @source AS source;",
                    [("@source", new Uri(source.DataSource).AbsoluteUri + "?mode=ro")], cancellationToken).ConfigureAwait(false);
                if (MapReplicationWriteFailure(attached) is { } attachFailure)
                {
                    return attachFailure;
                }

                await using var tx = conn.BeginTransaction(deferred: true);
                var tables = await SqliteAdapter.QueryAsync(conn, tx, "SELECT name FROM source.sqlite_schema WHERE type = 'table';",
                    [], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
                if (tables is not IReadOnlyList<string> names)
                {
                    return QueryFailure(tables);
                }

                if (names.Contains("_ts_dicts", StringComparer.Ordinal))
                {
                    _ = await PayloadCodec.LoadDictionariesAsync(source, null, cancellationToken).ConfigureAwait(false);
                }

                if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, QueueSnapshotMetadataSql, [], cancellationToken).ConfigureAwait(false)) is { } failed)
                {
                    return failed;
                }

                foreach (var table in QueueSnapshotTables)
                {
                    if (!names.Contains(table, StringComparer.Ordinal))
                    {
                        continue;
                    }

                    var sql = $"CREATE TABLE main.{table} AS SELECT * FROM source.{table};";
                    if (table == "_ts_queue_origins")
                    {
                        sql += "CREATE UNIQUE INDEX queue_origin_name ON _ts_queue_origins(name);";
                    }

                    if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, sql, [], cancellationToken).ConfigureAwait(false)) is { } copyFailure)
                    {
                        return copyFailure;
                    }
                }

                return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure
                    ? commitFailure
                    : new SnapshotExported(path, new FileInfo(path).Length, 0, 0);
            }
            catch (SqliteException exception)
            {
                return new StorageFailure(exception.Message);
            }
        }
    }
}
