using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private static async ValueTask<bool> InsertBucketLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string projectId,
        string name,
        long createdAtMs,
        long hlc,
        string originNode,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO buckets (id, project_id, name, object_count, total_bytes, created_at_ms, hlc, origin_node)
            VALUES (@id, @projectId, @name, 0, 0, @createdAtMs, @hlc, @originNode)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                created_at_ms = excluded.created_at_ms,
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                object_count = 0,
                total_bytes = 0
            WHERE EXISTS (
                SELECT 1 FROM bucket_tombstones bt
                WHERE (bt.bucket_id = buckets.id OR (bt.bucket_name <> '' AND bt.project_id = buckets.project_id AND bt.bucket_name = buckets.name))
                  AND (buckets.hlc < bt.hlc OR (buckets.hlc = bt.hlc AND buckets.origin_node <= bt.origin_node)));
            """;
        cmd.Parameters.AddWithValue("@id", bucketId);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@createdAtMs", createdAtMs);
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@originNode", originNode);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async ValueTask SetBucketVersionLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        long hlc,
        string originNode,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE buckets SET hlc = @hlc, origin_node = @originNode WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", bucketId);
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@originNode", originNode);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask<BlobUpsert> UpsertBlobLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        BlobRow blob,
        int refDelta,
        CancellationToken cancellationToken)
    {
        int? previousState = null;
        await using (var existsCmd = conn.CreateCommand())
        {
            existsCmd.Transaction = tx;
            existsCmd.CommandText = "SELECT state FROM blobs WHERE blob_id = @blobId LIMIT 1;";
            existsCmd.Parameters.AddWithValue("@blobId", blob.BlobId);
            previousState = await existsCmd.ExecuteScalarAsync(cancellationToken) is long state ? (int)state : null;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO blobs (blob_id, project_id, storage_key, sha256, crc32c, size_bytes, state, ref_count, created_at_ms)
            VALUES (@blobId, @projectId, @storageKey, @sha256, @crc32c, @sizeBytes, @state, 1, @createdAtMs)
            ON CONFLICT(blob_id) DO UPDATE SET
                ref_count = ref_count + @refDelta,
                state = excluded.state;
            DELETE FROM storage_jobs WHERE kind = 1 AND payload = @blobId;
            """;
        cmd.Parameters.AddWithValue("@blobId", blob.BlobId);
        cmd.Parameters.AddWithValue("@projectId", blob.ProjectId);
        cmd.Parameters.AddWithValue("@storageKey", blob.StorageKey);
        cmd.Parameters.AddWithValue("@sha256", blob.Sha256);
        cmd.Parameters.AddWithValue("@crc32c", blob.Crc32C is { } crc ? (long)crc : DBNull.Value);
        cmd.Parameters.AddWithValue("@sizeBytes", blob.SizeBytes);
        cmd.Parameters.AddWithValue("@state", blob.State);
        cmd.Parameters.AddWithValue("@createdAtMs", blob.CreatedAtMs);
        cmd.Parameters.AddWithValue("@refDelta", refDelta);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return new BlobUpsert(previousState is null, previousState == BlobStateDeleting);
    }

    private static async ValueTask UpsertObjectLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ObjectRow row,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO objects (bucket_id, object_key, id, version_id, blob_id, content_type, size_bytes, sha256, etag, custom_meta,
                                 created_at_ms, updated_at_ms, hlc, origin_node, gen_hlc, gen_origin)
            VALUES (@bucketId, @objectKey, @id, @versionId, @blobId, @contentType, @sizeBytes, @sha256, @etag, @customMeta,
                    @createdAtMs, @updatedAtMs, @hlc, @originNode, @genHlc, @genOrigin)
            ON CONFLICT(bucket_id, object_key) DO UPDATE SET
                id = excluded.id,
                version_id = excluded.version_id,
                blob_id = excluded.blob_id,
                content_type = excluded.content_type,
                size_bytes = excluded.size_bytes,
                sha256 = excluded.sha256,
                etag = excluded.etag,
                custom_meta = excluded.custom_meta,
                created_at_ms = excluded.created_at_ms,
                updated_at_ms = excluded.updated_at_ms,
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                gen_hlc = excluded.gen_hlc,
                gen_origin = excluded.gen_origin;
            """;
        var customMeta = CustomMetaBytes(row.CustomMetaJson);
        cmd.Parameters.AddWithValue("@bucketId", row.BucketId);
        cmd.Parameters.AddWithValue("@objectKey", row.ObjectKey);
        cmd.Parameters.AddWithValue("@id", row.Id);
        cmd.Parameters.AddWithValue("@versionId", row.VersionId);
        cmd.Parameters.AddWithValue("@blobId", row.BlobId);
        cmd.Parameters.AddWithValue("@contentType", row.ContentType);
        cmd.Parameters.AddWithValue("@sizeBytes", row.SizeBytes);
        cmd.Parameters.AddWithValue("@sha256", row.Sha256);
        cmd.Parameters.AddWithValue("@etag", row.ETag);
        cmd.Parameters.AddWithValue("@customMeta", customMeta is null ? DBNull.Value : customMeta);
        cmd.Parameters.AddWithValue("@createdAtMs", row.CreatedAtMs);
        cmd.Parameters.AddWithValue("@updatedAtMs", row.UpdatedAtMs);
        cmd.Parameters.AddWithValue("@hlc", row.Hlc);
        cmd.Parameters.AddWithValue("@originNode", row.OriginNode);
        cmd.Parameters.AddWithValue("@genHlc", row.GenHlc);
        cmd.Parameters.AddWithValue("@genOrigin", row.GenOrigin);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask DeleteObjectRowLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string objectKey,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM objects WHERE bucket_id = @bucketId AND object_key = @key;";
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@key", objectKey);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask DeleteObjectTombstoneLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string objectKey,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM object_tombstones WHERE bucket_id = @bucketId AND object_key = @key;";
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@key", objectKey);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask UpsertObjectTombstoneLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string projectId,
        string objectKey,
        long hlc,
        string originNode,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO object_tombstones (bucket_id, project_id, object_key, hlc, origin_node, deleted_at_ms)
            VALUES (@bucketId, @projectId, @objectKey, @hlc, @originNode, @deletedAtMs)
            ON CONFLICT(bucket_id, object_key) DO UPDATE SET
                project_id = excluded.project_id,
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                deleted_at_ms = excluded.deleted_at_ms;
            """;
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@objectKey", objectKey);
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@originNode", originNode);
        cmd.Parameters.AddWithValue("@deletedAtMs", nowMs);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask UpsertBucketTombstoneLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string projectId,
        string bucketName,
        long hlc,
        string originNode,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO bucket_tombstones (bucket_id, project_id, hlc, origin_node, deleted_at_ms, bucket_name)
            VALUES (@bucketId, @projectId, @hlc, @originNode, @deletedAtMs, @bucketName)
            ON CONFLICT(bucket_id) DO UPDATE SET
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                deleted_at_ms = excluded.deleted_at_ms,
                bucket_name = CASE WHEN excluded.bucket_name <> '' THEN excluded.bucket_name ELSE bucket_tombstones.bucket_name END;
            """;
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@bucketName", bucketName);
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@originNode", originNode);
        cmd.Parameters.AddWithValue("@deletedAtMs", nowMs);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask UpsertProjectTombstoneLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        long hlc,
        string originNode,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO project_tombstones (project_id, hlc, origin_node, deleted_at_ms)
            VALUES (@projectId, @hlc, @originNode, @deletedAtMs)
            ON CONFLICT(project_id) DO UPDATE SET
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                deleted_at_ms = excluded.deleted_at_ms;
            """;
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@originNode", originNode);
        cmd.Parameters.AddWithValue("@deletedAtMs", nowMs);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record BlobRow(
        string BlobId,
        string ProjectId,
        string StorageKey,
        byte[] Sha256,
        uint? Crc32C,
        long SizeBytes,
        int State,
        long CreatedAtMs);

    private sealed record ObjectRow(
        string BucketId,
        string ObjectKey,
        string Id,
        string VersionId,
        string BlobId,
        string ContentType,
        long SizeBytes,
        byte[] Sha256,
        string ETag,
        string? CustomMetaJson,
        long CreatedAtMs,
        long UpdatedAtMs,
        long Hlc,
        string OriginNode,
        long GenHlc,
        string GenOrigin);
}
