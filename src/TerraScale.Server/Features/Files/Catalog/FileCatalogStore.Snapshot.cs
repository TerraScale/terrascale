using System.Text;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private async ValueTask<List<FileOpLogRecord>> ReadSnapshotPhaseAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileSnapshotCursor cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@afterId", cursor.AfterBucketId);
        cmd.Parameters.AddWithValue("@afterKey", cursor.AfterKey);
        cmd.Parameters.AddWithValue("@limit", limit);
        switch (cursor.Phase)
        {
            case FileSnapshotPhase.ProjectTombstones:
                cmd.CommandText = "SELECT project_id, hlc, origin_node FROM project_tombstones WHERE project_id > @afterId ORDER BY project_id LIMIT @limit;";
                return await ReadRowsAsync(cmd, static r => new FileOpLogRecord(0, r.GetInt64(1), r.GetString(2), FileOpKind.ProjectPurge, r.GetString(0), string.Empty, null, null, null, null), cancellationToken);
            case FileSnapshotPhase.BucketTombstones:
                cmd.CommandText = "SELECT bucket_id, project_id, hlc, origin_node, bucket_name FROM bucket_tombstones WHERE bucket_id > @afterId ORDER BY bucket_id LIMIT @limit;";
                return await ReadRowsAsync(
                    cmd,
                    static r => new FileOpLogRecord(0, r.GetInt64(2), r.GetString(3), FileOpKind.BucketDelete, r.GetString(1), r.GetString(0), null, null, null, r.GetString(4) is { Length: > 0 } name ? SerializeBucketNamePayload(name) : null),
                    cancellationToken);
            case FileSnapshotPhase.ObjectTombstones:
                cmd.CommandText =
                    """
                    SELECT t.bucket_id, t.object_key, t.project_id, t.hlc, t.origin_node, b.name
                    FROM object_tombstones t
                    LEFT JOIN buckets b ON b.id = t.bucket_id
                    WHERE (t.bucket_id, t.object_key) > (@afterId, @afterKey)
                    ORDER BY t.bucket_id, t.object_key
                    LIMIT @limit;
                    """;
                return await ReadRowsAsync(
                    cmd,
                    static r => new FileOpLogRecord(0, r.GetInt64(3), r.GetString(4), FileOpKind.ObjectDelete, r.GetString(2), r.GetString(0), r.GetString(1), null, null, r.IsDBNull(5) ? null : SerializeBucketNamePayload(r.GetString(5))),
                    cancellationToken);
            case FileSnapshotPhase.Buckets:
                cmd.CommandText = $"SELECT b.id, b.project_id, b.name, b.created_at_ms, b.hlc, b.origin_node FROM buckets b WHERE b.id > @afterId AND NOT {BucketCoveredSql} ORDER BY b.id LIMIT @limit;";
                return await ReadRowsAsync(
                    cmd,
                    static r => new FileOpLogRecord(0, r.GetInt64(4), r.GetString(5), FileOpKind.BucketPut, r.GetString(1), r.GetString(0), null, null, null, SerializeBucketPutPayload(r.GetString(2), r.GetInt64(3))),
                    cancellationToken);
            case FileSnapshotPhase.Objects:
                cmd.CommandText =
                    $"""
                    SELECT o.bucket_id, o.object_key, b.project_id, o.id, o.version_id, o.blob_id, bl.storage_key, o.content_type,
                           o.size_bytes, o.sha256, o.etag, bl.crc32c, bl.state, o.custom_meta, o.created_at_ms, o.updated_at_ms,
                           o.hlc, o.origin_node, b.name, o.gen_hlc, o.gen_origin,
                           EXISTS (SELECT 1 FROM storage_jobs j WHERE j.job_id = @fetchPrefix || o.blob_id)
                    FROM objects o
                    JOIN buckets b ON b.id = o.bucket_id
                    JOIN blobs bl ON bl.blob_id = o.blob_id
                    WHERE (o.bucket_id, o.object_key) > (@afterId, @afterKey) AND NOT {ObjectCoveredSql}
                    ORDER BY o.bucket_id, o.object_key
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@fetchPrefix", FetchJobPrefix);
                return await ReadRowsAsync(cmd, ReadSnapshotObject, cancellationToken);
            default:
                return [];
        }
    }

    private FileOpLogRecord ReadSnapshotObject(SqliteDataReader reader)
    {
        var storedRemotely = reader.GetInt32(12) == BlobStateRemote;
        var awaitingFetch = reader.GetInt64(21) != 0;
        var storageScope = storedRemotely && !awaitingFetch && LocalBlobState == BlobStateRemote && _storageScope.Length > 0
            ? _storageScope
            : null;
        var payload = SerializeObjectPutPayload(
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(7),
            reader.GetInt64(8),
            Convert.ToHexStringLower((byte[])reader.GetValue(9)),
            reader.GetString(10),
            reader.IsDBNull(11) ? null : (uint)reader.GetInt64(11),
            storedRemotely,
            reader.IsDBNull(13) ? null : Encoding.UTF8.GetString((byte[])reader.GetValue(13)),
            reader.GetInt64(14),
            reader.GetInt64(15),
            reader.GetString(18),
            reader.GetInt64(19),
            reader.GetString(20),
            storageScope);
        return new FileOpLogRecord(
            0,
            reader.GetInt64(16),
            reader.GetString(17),
            FileOpKind.ObjectPut,
            reader.GetString(2),
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(5),
            reader.GetString(6),
            payload);
    }

    private static async ValueTask<List<FileOpLogRecord>> ReadRowsAsync(
        SqliteCommand cmd,
        Func<SqliteDataReader, FileOpLogRecord> map,
        CancellationToken cancellationToken)
    {
        var items = new List<FileOpLogRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(map(reader));
        }

        return items;
    }
}
