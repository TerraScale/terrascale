using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly union OpLogAppendOutcome(
    OpLogEntry,
    SqliteUniqueViolation,
    SqliteForeignKeyViolation,
    SqliteConstraintViolation,
    SqliteBusy,
    SqliteStorageFailure);

internal static class OpLogWriter
{
    public static OpLogEntry CreateLocal(
        string nodeId,
        long hlc,
        string kind,
        string collection,
        string? docId,
        string payload,
        string createdAt,
        TimeProvider timeProvider) =>
        new(0, Ulid.NewUlid(timeProvider.GetUtcNow()).ToString(), nodeId, hlc, kind, collection, docId, payload, createdAt);

    public static async ValueTask<OpLogAppendOutcome> AppendAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var inserted = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            """
            INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at)
            VALUES (@opId, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt)
            RETURNING seq;
            """,
            [
                ("@opId", entry.OpId),
                ("@origin", entry.OriginNode),
                ("@hlc", entry.Hlc),
                ("@kind", entry.Kind),
                ("@collection", entry.Collection),
                ("@docId", entry.DocId),
                ("@payload", entry.Payload),
                ("@createdAt", entry.CreatedAt),
            ],
            cancellationToken).ConfigureAwait(false);

        return inserted switch
        {
            SqliteScalarValue { Value: long seq } => await UpdateWatermarkAsync(conn, tx, entry with { Seq = seq }, now, cancellationToken).ConfigureAwait(false),
            SqliteScalarValue => new SqliteStorageFailure("Op log insert did not return a sequence number."),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    public static ValueTask<SqliteWriteOutcome> UpsertDocVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string docId,
        long hlc,
        string originNode,
        bool deleted,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            """
            INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted)
            VALUES (@collection, @docId, @hlc, @origin, @deleted)
            ON CONFLICT(collection, doc_id) DO UPDATE SET
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                deleted = excluded.deleted;
            """,
            [
                ("@collection", collection),
                ("@docId", docId),
                ("@hlc", hlc),
                ("@origin", originNode),
                ("@deleted", deleted ? 1L : 0L),
            ],
            cancellationToken);

    public static ValueTask<SqliteWriteOutcome> ClearDocVersionsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "DELETE FROM _ts_doc_versions WHERE collection = @collection;",
            [("@collection", collection)],
            cancellationToken);

    public static ValueTask<SqliteWriteOutcome> UpsertPeerCursorAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string peerNode,
        long lastSeq,
        string now,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            """
            INSERT INTO _ts_peer_cursors (peer_node, last_seq, updated_at)
            VALUES (@peer, @seq, @now)
            ON CONFLICT(peer_node) DO UPDATE SET
                last_seq = MAX(last_seq, excluded.last_seq),
                updated_at = excluded.updated_at;
            """,
            [("@peer", peerNode), ("@seq", lastSeq), ("@now", now)],
            cancellationToken);

    private static async ValueTask<OpLogAppendOutcome> UpdateWatermarkAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry recorded,
        string now,
        CancellationToken cancellationToken)
    {
        var updated = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            """
            INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at)
            VALUES (@origin, @seq, @hlc, @now)
            ON CONFLICT(origin_node) DO UPDATE SET
                max_seq = MAX(max_seq, excluded.max_seq),
                max_hlc = MAX(max_hlc, excluded.max_hlc),
                updated_at = excluded.updated_at;
            """,
            [("@origin", recorded.OriginNode), ("@seq", recorded.Seq), ("@hlc", recorded.Hlc), ("@now", now)],
            cancellationToken).ConfigureAwait(false);

        return updated switch
        {
            int => recorded,
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }
}
