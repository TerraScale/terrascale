using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string PeerCursorSql = "SELECT last_seq FROM _ts_peer_cursors WHERE peer_node = @peer LIMIT 1;";

    private const string MetaValueSql = "SELECT value FROM _ts_meta WHERE key = @key LIMIT 1;";

    private const string PullBatchSql =
        $"""
        SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, {OpLogPayload.Read}, created_at, epoch_hlc, epoch_origin
        FROM (
            SELECT *, SUM(bytes) OVER (ORDER BY seq ROWS UNBOUNDED PRECEDING) - bytes AS bytes_before
            FROM (
                SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin, CASE WHEN typeof(payload)='blob' THEN ts_size(payload) ELSE LENGTH(CAST(payload AS BLOB)) END AS bytes
                FROM _ts_oplog
                WHERE seq > @after
                ORDER BY seq ASC
                LIMIT @limit))
        WHERE bytes_before < @maxBytes
        ORDER BY seq ASC;
        """;

    private const string OriginMaxHlcSql =
        """
        SELECT MAX(
            COALESCE((SELECT max_hlc FROM _ts_origin_watermarks WHERE origin_node = @origin LIMIT 1), 0),
            COALESCE((SELECT MAX(hlc) FROM _ts_oplog WHERE origin_node = @origin), 0)
        );
        """;

    private readonly record struct KeptConnection(DbLeaseSlot Slot, RawHotEntry Entry) : IDisposable
    {
        public sqlite3 Handle => Entry.Handle;

        public void Dispose() => Slot.ReturnRawLive(Entry);
    }

    public async ValueTask<PeerCursorOutcome> GetPeerCursorAsync(
        string databaseKey,
        string peerNode,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return 0L;
        }

        if (TryReadPeerCursorOnKept(databaseKey, peerNode) is { } cursor)
        {
            return cursor;
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => 0L,
            SqliteConnection conn => await RunGetPeerCursorAsync(conn, peerNode, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private KeptConnection? TryRentKeptConnection(string databaseKey)
    {
        if (_hot.TryEnterMaintenanceReader(databaseKey) is not { } slot)
        {
            return null;
        }

        if (slot.IsResting && !slot.IsSettling && slot.TryAcquireRawSlot())
        {
            if (slot.TryPopRawLive(out var entry))
            {
                return new KeptConnection(slot, entry);
            }

            slot.ReleaseRawSlot();
        }

        slot.ExitReader();
        return null;
    }

    private long? TryReadPeerCursorOnKept(string databaseKey, string peerNode)
    {
        if (TryRentKeptConnection(databaseKey) is not { } kept)
        {
            return null;
        }

        using (kept)
        {
            return TryReadLong(kept.Handle, PeerCursorSql, peerNode, out var cursor) ? cursor : null;
        }
    }

    private OpLogBatch? TryPullOpLogBatchOnKept(string databaseKey, long afterSeq, int limit, long maxPayloadBytes)
    {
        if (TryRentKeptConnection(databaseKey) is not { } kept)
        {
            return null;
        }

        using (kept)
        {
            if (raw.sqlite3_exec(kept.Handle, "BEGIN;") != raw.SQLITE_OK)
            {
                return null;
            }

            try
            {
                return ReadPullBatch(kept.Handle, databaseKey, afterSeq, limit, maxPayloadBytes);
            }
            finally
            {
                _ = raw.sqlite3_exec(kept.Handle, "ROLLBACK;");
            }
        }
    }

    private OpLogBatch? ReadPullBatch(sqlite3 db, string databaseKey, long afterSeq, int limit, long maxPayloadBytes)
    {
        var entries = new List<OpLogEntry>();
        long lastSeq = 0;
        long maxHlc = 0;
        var complete = TryReadRows(
                db,
                PullBatchSql,
                stmt => raw.sqlite3_bind_int64(stmt, 1, afterSeq) == raw.SQLITE_OK
                    && raw.sqlite3_bind_int64(stmt, 2, limit) == raw.SQLITE_OK
                    && raw.sqlite3_bind_int64(stmt, 3, maxPayloadBytes) == raw.SQLITE_OK,
                stmt => TryAddStoredEntry(stmt, entries))
            & TryReadRows(
                db,
                OpLogStatsSql,
                static _ => true,
                stmt =>
                {
                    (lastSeq, maxHlc) = (raw.sqlite3_column_int64(stmt, 0), raw.sqlite3_column_int64(stmt, 1));
                    return true;
                })
            & TryReadLong(db, OriginMaxHlcSql, nodeId, out var originMax)
            & TryReadMetaLong(db, RestoreEpochMetaKey, out var restoreEpoch)
            & TryReadMetaLong(db, CompactedThroughMetaKey, out var compactedThrough)
            & TryReadMetaLong(db, QueueCompactedThroughMetaKey, out var queueCompactedThrough);
        return complete
            ? new OpLogBatch(databaseKey, entries, entries.Count > 0 && entries[^1].Seq < lastSeq, lastSeq, maxHlc, originMax, restoreEpoch)
            {
                CompactedThrough = compactedThrough,
                QueueCompactedThrough = queueCompactedThrough,
            }
            : null;
    }

    private static bool TryAddStoredEntry(sqlite3_stmt stmt, List<OpLogEntry> entries)
    {
        if (IsNull(stmt, 1) || IsNull(stmt, 2) || IsNull(stmt, 4) || IsNull(stmt, 5) || IsNull(stmt, 7) || IsNull(stmt, 8))
        {
            return false;
        }

        entries.Add(ReadStoredEntry(stmt));
        return true;
    }

    private static OpLogEntry ReadStoredEntry(sqlite3_stmt stmt) =>
        new(
            raw.sqlite3_column_int64(stmt, 0),
            Text(stmt, 1),
            Text(stmt, 2),
            raw.sqlite3_column_int64(stmt, 3),
            Text(stmt, 4),
            Text(stmt, 5),
            IsNull(stmt, 6) ? null : Text(stmt, 6),
            PayloadText(stmt, 7),
            Text(stmt, 8))
        {
            Epoch = IsNull(stmt, 9) ? null : new CollectionEpoch(raw.sqlite3_column_int64(stmt, 9), IsNull(stmt, 10) ? string.Empty : Text(stmt, 10)),
        };

    private static string PayloadText(sqlite3_stmt stmt, int column) =>
        raw.sqlite3_column_type(stmt, column) == raw.SQLITE_BLOB
            ? PayloadCodec.DecodeStringOrRaw(raw.sqlite3_column_blob(stmt, column))
            : Text(stmt, column);

    private static bool IsNull(sqlite3_stmt stmt, int column) => raw.sqlite3_column_type(stmt, column) == raw.SQLITE_NULL;

    private static string Text(sqlite3_stmt stmt, int column) => raw.sqlite3_column_text(stmt, column).utf8_to_string() ?? string.Empty;

    private static bool TryReadLong(sqlite3 db, string sql, string argument, out long value)
    {
        long found = 0;
        var complete = TryReadRows(
            db,
            sql,
            stmt => raw.sqlite3_bind_text(stmt, 1, argument) == raw.SQLITE_OK,
            stmt =>
            {
                found = raw.sqlite3_column_int64(stmt, 0);
                return true;
            });
        value = found;
        return complete;
    }

    private static bool TryReadMetaLong(sqlite3 db, string key, out long value)
    {
        long found = 0;
        var complete = TryReadRows(
            db,
            MetaValueSql,
            stmt => raw.sqlite3_bind_text(stmt, 1, key) == raw.SQLITE_OK,
            stmt => long.TryParse(Text(stmt, 0), NumberStyles.Integer, CultureInfo.InvariantCulture, out found));
        value = found;
        return complete;
    }

    private static bool TryReadRows(sqlite3 db, string sql, Func<sqlite3_stmt, bool> bind, Func<sqlite3_stmt, bool> read)
    {
        if (raw.sqlite3_prepare_v2(db, sql, out var stmt) != raw.SQLITE_OK)
        {
            stmt?.Dispose();
            return false;
        }

        using (stmt)
        {
            if (!bind(stmt))
            {
                return false;
            }

            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if (!read(stmt))
                {
                    return false;
                }
            }

            return rc == raw.SQLITE_DONE;
        }
    }
}
