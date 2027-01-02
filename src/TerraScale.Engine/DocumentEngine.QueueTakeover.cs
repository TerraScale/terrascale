using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct QueuesTaken(int Queues);

public readonly record struct QueueChangesUnseen(string Queue, string PeerNode);

public readonly union TakeQueuesOutcome(QueuesTaken, QueueChangesUnseen, StorageFailure);

public sealed partial class DocumentEngine
{
    private const string AttachCopySql = "ATTACH DATABASE @path AS copy;";

    private const string CopyEpochSql = "SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM copy._ts_meta WHERE key = @key), 0);";

    private const string NewerQueuesSql = $"""
        SELECT c.name, EXISTS (
            SELECT 1 FROM main._ts_oplog o
            WHERE o.origin_node = @self AND o.kind = '{OpLogKinds.Queue}'
              AND o.seq > COALESCE((SELECT p.last_seq FROM copy._ts_peer_cursors p WHERE p.peer_node = @self), 0)
              AND json_extract(ts_json(o.payload), '$.settings.name') = c.name
              AND NOT EXISTS (
                  SELECT 1 FROM copy._ts_oplog seen
                  WHERE seen.op_id = o.op_id AND seen.origin_node = o.origin_node AND seen.hlc = o.hlc
                    AND seen.kind = o.kind AND seen.superseded = 0 AND ts_json(seen.payload) = ts_json(o.payload)
                    AND NOT EXISTS (SELECT 1 FROM copy._ts_deferred_ops d WHERE d.op_id = o.op_id)
                    AND o.op_id NOT IN (SELECT op_id FROM copy._ts_dead_letters)))
        FROM copy._ts_queues c LEFT JOIN main._ts_queues m ON m.name = c.name
        WHERE m.name IS NULL OR c.version > m.version
        ORDER BY c.name;
        """;

    private const string TakeQueueSql = $"""
        DELETE FROM main._ts_jobs WHERE queue = @queue;
        DELETE FROM main._ts_job_keys WHERE queue = @queue;
        INSERT INTO main._ts_jobs (queue, id, body, created, due, lane, attempt, lease, dead, last_error, dead_reason, tenant, attempt_limit, traceparent, guest_key, priority, expires)
        SELECT queue, id, body, created, due, lane, attempt, lease, dead, last_error, dead_reason, tenant, attempt_limit, traceparent, guest_key, priority, expires FROM copy._ts_jobs WHERE queue = @queue ORDER BY seq;
        INSERT INTO main._ts_job_keys (queue, token, id, expires)
        SELECT queue, token, id, expires FROM copy._ts_job_keys WHERE queue = @queue;
        INSERT OR REPLACE INTO main._ts_queues (name, version, attempts, visibility, enqueued, acknowledged, deleted, jobs, dead, leased, config, flags)
        SELECT name, version, attempts, visibility, enqueued, acknowledged, deleted, jobs, dead, leased, config, flags FROM copy._ts_queues WHERE name = @queue;
        DELETE FROM main._ts_queue_topics WHERE queue = @queue;
        INSERT INTO main._ts_queue_topics (topic, queue, filter) SELECT topic, queue, filter FROM copy._ts_queue_topics WHERE queue = @queue;
        DELETE FROM main._ts_queue_origins WHERE name = @queue;
        INSERT INTO main._ts_queue_origins (name, origin, last_hlc, config_hlc, config_origin, delete_hlc, delete_origin, forked, last_version)
        SELECT name, origin, last_hlc, config_hlc, config_origin, delete_hlc, delete_origin, forked, last_version FROM copy._ts_queue_origins WHERE name = @queue;
        DELETE FROM main._ts_queue_lines WHERE queue = @queue;
        INSERT INTO main._ts_queue_lines (queue, first, origin, last)
        SELECT queue, first, origin, last FROM copy._ts_queue_lines WHERE queue = @queue;
        UPDATE main._ts_meta SET value = (SELECT value FROM copy._ts_meta WHERE key = @since)
        WHERE key = @since AND CAST(value AS INTEGER) < (SELECT CAST(value AS INTEGER) FROM copy._ts_meta WHERE key = @since);
        INSERT OR IGNORE INTO main._ts_job_tombstones (queue, id, hlc, origin, ts)
        SELECT queue, id, hlc, origin, ts FROM copy._ts_job_tombstones WHERE queue = @queue;
        DELETE FROM main._ts_queue_copied WHERE queue = @queue;
        INSERT INTO main._ts_queue_copied (queue, origin, version, hlc)
        SELECT @queue, r.origin, (SELECT version FROM copy._ts_queues WHERE name = @queue), MAX(r.hlc) FROM (
            SELECT origin_node AS origin, hlc FROM copy._ts_oplog WHERE kind = '{OpLogKinds.Queue}' AND json_extract(ts_json(payload), '$.settings.name') = @queue
            UNION ALL SELECT w.origin_node, w.max_hlc FROM copy._ts_origin_watermarks w WHERE NOT EXISTS (
                SELECT 1 FROM copy._ts_oplog o WHERE o.origin_node = w.origin_node AND o.kind = '{OpLogKinds.Queue}' AND json_extract(ts_json(o.payload), '$.settings.name') = @queue)
            UNION ALL SELECT origin, hlc FROM copy._ts_queue_copied WHERE queue = @queue) r
        GROUP BY r.origin;
        """;

    private const string CopyHasDictsSql = "SELECT 1 FROM copy.sqlite_schema WHERE type = 'table' AND name = '_ts_dicts' LIMIT 1;";

    private const string CopyDictsToMainSql = """
        CREATE TABLE IF NOT EXISTS main._ts_dicts (
            dict_id INTEGER PRIMARY KEY,
            collection TEXT NOT NULL,
            bytes BLOB NOT NULL
        ) WITHOUT ROWID;
        INSERT OR IGNORE INTO main._ts_dicts (dict_id, collection, bytes)
        SELECT dict_id, collection, bytes FROM copy._ts_dicts;
        """;

    private const string TakenLabelSql = "SELECT 1 FROM main._ts_jobs WHERE queue = @queue AND tenant <> '' LIMIT 1;";

    private const string TakenPrioritySql = "SELECT 1 FROM main._ts_queues WHERE name = @queue AND flags & 1 LIMIT 1;";

    private readonly record struct NewerQueue(string Name, bool Unseen);

    private static string QueuesTakenKey(string peerNode, long restoreEpoch) => $"queues_taken:{restoreEpoch}:{peerNode}";

    public async ValueTask<PeerCursorOutcome> QueuesTakenThroughAsync(string databaseKey, string peerNode, long restoreEpoch, CancellationToken cancellationToken = default) =>
        await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false) switch
        {
            SqliteConnection conn => await ReadQueuesTakenAsync(conn, QueuesTakenKey(peerNode, restoreEpoch), cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal => 0L,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };

    private static async ValueTask<PeerCursorOutcome> ReadQueuesTakenAsync(SqliteConnection conn, string key, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await ReadMetaLongAsync(conn, null, key, cancellationToken).ConfigureAwait(false) switch
            {
                long through => through,
                StorageFailure failure => failure,
            };
        }
    }

    public async ValueTask<TakeQueuesOutcome> TakeNewerQueuesAsync(
        string databaseKey,
        string copyPath,
        string peerNode,
        long restoreEpoch,
        long through,
        CancellationToken cancellationToken = default)
    {
        if (await PrepareCopiedQueuesAsync(copyPath, peerNode, cancellationToken).ConfigureAwait(false) is { } unprepared)
        {
            return unprepared;
        }

        TakeQueuesOutcome taken;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!DatabaseExists(databaseKey))
            {
                return StorageFailure.Busy($"Database '{databaseKey}' is not on this server any more.");
            }

            var tombstone = await SnapshotPredatesTombstoneAsync(databaseKey, copyPath, cancellationToken).ConfigureAwait(false);
            if (tombstone is not bool predates || predates)
            {
                return tombstone is StorageFailure unread ? unread : StorageFailure.Busy("The queue snapshot predates a database deletion.");
            }

            var local = await ReadLocalLastSeqAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (local is not long lastSeq || lastSeq == 0)
            {
                return local is StorageFailure failure ? failure : StorageFailure.Busy("The database needs a full snapshot.");
            }

            taken = await SqliteAdapter.OpenDirectAsync(DatabasePath(databaseKey), cancellationToken).ConfigureAwait(false) switch
            {
                SqliteConnection conn => await TakeFromCopyAsync(conn, copyPath, peerNode, restoreEpoch, through, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
            if (taken is QueuesTaken { Queues: > 0 })
            {
                QueueStore.InvalidateDatabaseDicts(DatabasePath(databaseKey));
                BumpDatabaseWriteEpoch(databaseKey);
            }
        }

        if (taken is QueuesTaken && _databaseBacklogs.ContainsKey(databaseKey))
        {
            RequestParkedDrain(databaseKey);
        }

        return taken;
    }

    private async ValueTask<StorageFailure?> PrepareCopiedQueuesAsync(string copyPath, string peerNode, CancellationToken cancellationToken)
    {
        var opened = await SqliteAdapter.OpenDirectAsync(copyPath, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => null,
            };
        }

        await using (conn)
        {
            await using var tx = conn.BeginTransaction();
            return EnsureQueueSchema(conn, tx)
                ?? await TakeOverQueueLinesAsync(conn, tx, peerNode, cancellationToken).ConfigureAwait(false)
                ?? MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
        }
    }

    private StorageFailure? EnsureQueueSchema(SqliteConnection conn, SqliteTransaction tx)
    {
        try
        {
            var store = new QueueStore(conn, tx, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            store.EnsureSchema();
            store.EnsureMergeSchema();
            return null;
        }
        catch (SqliteException exception)
        {
            return new StorageFailure(exception.Message);
        }
    }

    private async ValueTask<TakeQueuesOutcome> TakeFromCopyAsync(
        SqliteConnection conn,
        string copyPath,
        string peerNode,
        long restoreEpoch,
        long through,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var attached = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, null, AttachCopySql, [("@path", copyPath)], cancellationToken).ConfigureAwait(false));
            if (attached is { } unattached)
            {
                return unattached;
            }

            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
            {
                return refused;
            }

            await using var tx = opened;
            var taken = EnsureQueueSchema(conn, tx) is { } unprepared
                ? unprepared
                : await ReplaceNewerQueuesAsync(conn, tx, peerNode, restoreEpoch, through, cancellationToken).ConfigureAwait(false);
            if (taken is not QueuesTaken)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return taken;
            }

            return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } uncommitted ? uncommitted : taken;
        }
    }

    private async ValueTask<TakeQueuesOutcome> ReplaceNewerQueuesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string peerNode,
        long restoreEpoch,
        long through,
        CancellationToken cancellationToken)
    {
        var epochs = await SqliteAdapter.QueryAsync(conn, tx, CopyEpochSql, [("@key", RestoreEpochMetaKey)], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
        if (epochs is not IReadOnlyList<long> { Count: 1 } copied)
        {
            return QueryFailure(epochs);
        }

        var local = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        if (local is not long epoch || epoch != restoreEpoch || copied[0] != restoreEpoch)
        {
            return local is StorageFailure unread ? unread : StorageFailure.Busy("The database was restored while its queues were being copied.");
        }

        var found = await SqliteAdapter.QueryAsync(conn, tx, NewerQueuesSql, [("@self", nodeId)], static reader => new NewerQueue(reader.GetString(0), reader.GetBoolean(1)), cancellationToken).ConfigureAwait(false);
        if (found is not IReadOnlyList<NewerQueue> newer)
        {
            return QueryFailure(found);
        }

        if (newer.Count > 0)
        {
            var hasDicts = await SqliteAdapter.QueryAsync(conn, tx, CopyHasDictsSql, [], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
            if (hasDicts is not IReadOnlyList<long> dictRows)
            {
                return QueryFailure(hasDicts);
            }

            if (dictRows.Count > 0)
            {
                if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, CopyDictsToMainSql, [], cancellationToken).ConfigureAwait(false)) is { } dictFailure)
                {
                    return dictFailure;
                }

                await PayloadCodec.LoadDictionariesAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            }
        }

        for (var i = 0; i < newer.Count; i++)
        {
            if (newer[i].Unseen)
            {
                return new QueueChangesUnseen(newer[i].Name, peerNode);
            }

            if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, TakeQueueSql, [("@queue", newer[i].Name), ("@since", QueueStore.LinesSinceMetaKey)], cancellationToken).ConfigureAwait(false)) is { } failure)
            {
                return failure;
            }

            var labeled = await SqliteAdapter.QueryAsync(conn, tx, TakenLabelSql, [("@queue", newer[i].Name)], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
            if (labeled is not IReadOnlyList<long> labels)
            {
                return QueryFailure(labeled);
            }

            if (labels.Count > 0 && MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, QueueStore.LabelIndexes, [], cancellationToken).ConfigureAwait(false)) is { } unindexed)
            {
                return unindexed;
            }

            var urgent = await SqliteAdapter.QueryAsync(conn, tx, TakenPrioritySql, [("@queue", newer[i].Name)], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
            if (urgent is not IReadOnlyList<long> prioritized)
            {
                return QueryFailure(urgent);
            }

            if (prioritized.Count > 0 && MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, QueueStore.PriorityIndexSql, [], cancellationToken).ConfigureAwait(false)) is { } unordered)
            {
                return unordered;
            }
        }

        var noted = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
            conn, tx, RaiseCompactedThroughSql, [("@key", QueuesTakenKey(peerNode, restoreEpoch)), ("@seq", through)], cancellationToken).ConfigureAwait(false));
        return noted is { } unnoted ? unnoted : new QueuesTaken(newer.Count);
    }
}
