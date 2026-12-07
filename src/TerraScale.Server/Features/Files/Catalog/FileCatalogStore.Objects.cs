using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string SelectObjectColumns = """
        SELECT o.id, o.bucket_id, b.project_id, b.name, o.object_key, o.version_id, o.blob_id, bl.storage_key,
               o.content_type, o.size_bytes, o.sha256, o.etag, o.custom_meta, o.created_at_ms, o.updated_at_ms
        """;

    public ValueTask<CatalogObjectCommitOutcome> CommitObjectAsync(
        CommitObjectInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var now = _timeProvider.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var hlc = _clock.Next();
        var sha256Bytes = input.Sha256Bytes.Length > 0
            ? input.Sha256Bytes
            : Convert.FromHexString(input.Sha256Hex);
        var sha256Hex = input.Sha256Hex.Length > 0
            ? input.Sha256Hex.ToLowerInvariant()
            : Convert.ToHexStringLower(sha256Bytes);
        var customMetaBytes = input.CustomMetaJson is { } meta ? Encoding.UTF8.GetBytes(meta) : null;
        var blobState = input.StoredRemotely ? BlobStateRemote : BlobStateLocal;
        var versionId = Ulid.NewUlid(now).ToString();

        return _db.WriteAsync<CatalogObjectCommitOutcome>(
            async (conn, tx, ct) =>
            {
                string? resolvedProjectId = null;
                string? resolvedBucketName = null;
                await using (var bucketCmd = conn.CreateCommand())
                {
                    bucketCmd.Transaction = tx;
                    bucketCmd.CommandText = "SELECT project_id, name FROM buckets WHERE id = @bucketId LIMIT 1;";
                    bucketCmd.Parameters.AddWithValue("@bucketId", input.BucketId);
                    await using var reader = await bucketCmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        resolvedProjectId = reader.GetString(0);
                        resolvedBucketName = reader.GetString(1);
                    }
                }

                if (resolvedProjectId is null || resolvedBucketName is null)
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogNotFound($"Bucket '{input.BucketId}' not found.");
                }

                string? existingId = null;
                string? existingBlobId = null;
                string? existingStorageKey = null;
                long existingCreatedAtMs = nowMs;
                await using (var existingCmd = conn.CreateCommand())
                {
                    existingCmd.Transaction = tx;
                    existingCmd.CommandText =
                        """
                        SELECT o.id, o.blob_id, bl.storage_key, o.created_at_ms
                        FROM objects o
                        JOIN blobs bl ON bl.blob_id = o.blob_id
                        WHERE o.bucket_id = @bucketId AND o.object_key = @key
                        LIMIT 1;
                        """;
                    existingCmd.Parameters.AddWithValue("@bucketId", input.BucketId);
                    existingCmd.Parameters.AddWithValue("@key", input.Key);
                    await using var reader = await existingCmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        existingId = reader.GetString(0);
                        existingBlobId = reader.GetString(1);
                        existingStorageKey = reader.GetString(2);
                        existingCreatedAtMs = reader.GetInt64(3);
                    }
                }

                if (existingId is not null && input.CreateOnly)
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogPreconditionFailed($"Object '{input.Key}' already exists.");
                }

                var objectId = existingId ?? Ulid.NewUlid(now).ToString();
                var createdAtMs = existingId is not null ? existingCreatedAtMs : nowMs;
                var sameBlob = existingBlobId is not null && string.Equals(existingBlobId, input.BlobId, StringComparison.Ordinal);

                await using (var blobCmd = conn.CreateCommand())
                {
                    blobCmd.Transaction = tx;
                    blobCmd.CommandText =
                        """
                        INSERT INTO blobs (blob_id, project_id, storage_key, sha256, crc32c, size_bytes, state, ref_count, created_at_ms)
                        VALUES (@blobId, @projectId, @storageKey, @sha256, @crc32c, @sizeBytes, @state, 1, @nowMs)
                        ON CONFLICT(blob_id) DO UPDATE SET
                            ref_count = ref_count + @refDelta,
                            state = excluded.state;
                        """;
                    blobCmd.Parameters.AddWithValue("@blobId", input.BlobId);
                    blobCmd.Parameters.AddWithValue("@projectId", resolvedProjectId);
                    blobCmd.Parameters.AddWithValue("@storageKey", input.StorageKey);
                    blobCmd.Parameters.AddWithValue("@sha256", sha256Bytes);
                    blobCmd.Parameters.AddWithValue("@crc32c", input.Crc32C is { } crc ? (long)crc : DBNull.Value);
                    blobCmd.Parameters.AddWithValue("@sizeBytes", input.SizeBytes);
                    blobCmd.Parameters.AddWithValue("@state", blobState);
                    blobCmd.Parameters.AddWithValue("@nowMs", nowMs);
                    blobCmd.Parameters.AddWithValue("@refDelta", sameBlob ? 0 : 1);
                    await blobCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var cancelDeleteCmd = conn.CreateCommand())
                {
                    cancelDeleteCmd.Transaction = tx;
                    cancelDeleteCmd.CommandText = "DELETE FROM storage_jobs WHERE kind = 1 AND payload = @blobId;";
                    cancelDeleteCmd.Parameters.AddWithValue("@blobId", input.BlobId);
                    await cancelDeleteCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var objCmd = conn.CreateCommand())
                {
                    objCmd.Transaction = tx;
                    objCmd.CommandText =
                        """
                        INSERT INTO objects (bucket_id, object_key, id, version_id, blob_id, content_type, size_bytes, sha256, etag, custom_meta, created_at_ms, updated_at_ms, hlc, origin_node)
                        VALUES (@bucketId, @objectKey, @id, @versionId, @blobId, @contentType, @sizeBytes, @sha256, @etag, @customMeta, @createdAtMs, @updatedAtMs, @hlc, @originNode)
                        ON CONFLICT(bucket_id, object_key) DO UPDATE SET
                            version_id = excluded.version_id,
                            blob_id = excluded.blob_id,
                            content_type = excluded.content_type,
                            size_bytes = excluded.size_bytes,
                            sha256 = excluded.sha256,
                            etag = excluded.etag,
                            custom_meta = excluded.custom_meta,
                            updated_at_ms = excluded.updated_at_ms,
                            hlc = excluded.hlc,
                            origin_node = excluded.origin_node;
                        """;
                    objCmd.Parameters.AddWithValue("@bucketId", input.BucketId);
                    objCmd.Parameters.AddWithValue("@objectKey", input.Key);
                    objCmd.Parameters.AddWithValue("@id", objectId);
                    objCmd.Parameters.AddWithValue("@versionId", versionId);
                    objCmd.Parameters.AddWithValue("@blobId", input.BlobId);
                    objCmd.Parameters.AddWithValue("@contentType", input.ContentType);
                    objCmd.Parameters.AddWithValue("@sizeBytes", input.SizeBytes);
                    objCmd.Parameters.AddWithValue("@sha256", sha256Bytes);
                    objCmd.Parameters.AddWithValue("@etag", input.ETag);
                    objCmd.Parameters.AddWithValue("@customMeta", customMetaBytes is null ? DBNull.Value : customMetaBytes);
                    objCmd.Parameters.AddWithValue("@createdAtMs", createdAtMs);
                    objCmd.Parameters.AddWithValue("@updatedAtMs", nowMs);
                    objCmd.Parameters.AddWithValue("@hlc", hlc);
                    objCmd.Parameters.AddWithValue("@originNode", _nodeId);
                    await objCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var clearTombstoneCmd = conn.CreateCommand())
                {
                    clearTombstoneCmd.Transaction = tx;
                    clearTombstoneCmd.CommandText = "DELETE FROM object_tombstones WHERE bucket_id = @bucketId AND object_key = @objectKey;";
                    clearTombstoneCmd.Parameters.AddWithValue("@bucketId", input.BucketId);
                    clearTombstoneCmd.Parameters.AddWithValue("@objectKey", input.Key);
                    await clearTombstoneCmd.ExecuteNonQueryAsync(ct);
                }

                string? replacedBlobId = null;
                string? replacedStorageKey = null;
                if (existingBlobId is not null && !sameBlob)
                {
                    replacedBlobId = existingBlobId;
                    replacedStorageKey = existingStorageKey;
                    _ = await DecrementBlobAndQueueDeleteAsync(conn, tx, existingBlobId, 1, nowMs, ct);
                }

                var payloadJson = SerializeObjectPutPayload(
                    objectId,
                    versionId,
                    input.ContentType,
                    input.SizeBytes,
                    sha256Hex,
                    input.ETag,
                    input.Crc32C,
                    input.StoredRemotely,
                    input.CustomMetaJson,
                    createdAtMs,
                    nowMs);
                await AppendOpLogAsync(
                    conn,
                    tx,
                    hlc,
                    _nodeId,
                    FileOpKind.ObjectPut,
                    resolvedProjectId,
                    input.BucketId,
                    input.Key,
                    input.BlobId,
                    input.StorageKey,
                    payloadJson,
                    ct);
                await tx.CommitAsync(ct);

                var record = new FileObjectRecord(
                    objectId,
                    input.BucketId,
                    resolvedProjectId,
                    resolvedBucketName,
                    input.Key,
                    versionId,
                    input.BlobId,
                    input.StorageKey,
                    input.ContentType,
                    input.SizeBytes,
                    sha256Hex,
                    input.ETag,
                    input.CustomMetaJson,
                    DateTimeOffset.FromUnixTimeMilliseconds(createdAtMs),
                    DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
                return new CommitObjectResult(record, replacedBlobId, replacedStorageKey);
            },
            ex => new FileCatalogStorageError($"Failed to commit object '{input.Key}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogObjectLookupOutcome> GetObjectAsync(
        string bucketId,
        string key,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogObjectLookupOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    {SelectObjectColumns}
                    FROM objects o
                    JOIN buckets b ON b.id = o.bucket_id
                    JOIN blobs bl ON bl.blob_id = o.blob_id
                    WHERE o.bucket_id = @bucketId AND o.object_key = @key
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@bucketId", bucketId);
                cmd.Parameters.AddWithValue("@key", key);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct)
                    ? ReadObject(reader)
                    : new FileCatalogNotFound($"Object '{key}' not found.");
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogObjectLookupOutcome> GetObjectByNameAsync(
        string projectId,
        string bucketName,
        string key,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogObjectLookupOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    {SelectObjectColumns}
                    FROM buckets b
                    JOIN objects o ON o.bucket_id = b.id
                    JOIN blobs bl ON bl.blob_id = o.blob_id
                    WHERE b.project_id = @projectId AND b.name = @bucketName AND o.object_key = @key
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.Parameters.AddWithValue("@bucketName", bucketName);
                cmd.Parameters.AddWithValue("@key", key);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct)
                    ? ReadObject(reader)
                    : new FileCatalogNotFound($"Object '{key}' not found.");
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogObjectDeleteOutcome> DeleteObjectAsync(
        string bucketId,
        string key,
        CancellationToken cancellationToken)
    {
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var hlc = _clock.Next();
        return _db.WriteAsync<CatalogObjectDeleteOutcome>(
            async (conn, tx, ct) =>
            {
                string? blobId = null;
                string? storageKey = null;
                long sizeBytes = 0;
                string? projectId = null;
                await using (var findCmd = conn.CreateCommand())
                {
                    findCmd.Transaction = tx;
                    findCmd.CommandText =
                        """
                        SELECT o.blob_id, bl.storage_key, o.size_bytes, b.project_id
                        FROM objects o
                        JOIN blobs bl ON bl.blob_id = o.blob_id
                        JOIN buckets b ON b.id = o.bucket_id
                        WHERE o.bucket_id = @bucketId AND o.object_key = @key
                        LIMIT 1;
                        """;
                    findCmd.Parameters.AddWithValue("@bucketId", bucketId);
                    findCmd.Parameters.AddWithValue("@key", key);
                    await using var reader = await findCmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        blobId = reader.GetString(0);
                        storageKey = reader.GetString(1);
                        sizeBytes = reader.GetInt64(2);
                        projectId = reader.GetString(3);
                    }
                }

                if (blobId is null || storageKey is null || projectId is null)
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogNotFound($"Object '{key}' not found.");
                }

                await using (var delCmd = conn.CreateCommand())
                {
                    delCmd.Transaction = tx;
                    delCmd.CommandText = "DELETE FROM objects WHERE bucket_id = @bucketId AND object_key = @key;";
                    delCmd.Parameters.AddWithValue("@bucketId", bucketId);
                    delCmd.Parameters.AddWithValue("@key", key);
                    await delCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var tombstoneCmd = conn.CreateCommand())
                {
                    tombstoneCmd.Transaction = tx;
                    tombstoneCmd.CommandText =
                        """
                        INSERT INTO object_tombstones (bucket_id, object_key, hlc, origin_node, deleted_at_ms)
                        VALUES (@bucketId, @objectKey, @hlc, @originNode, @deletedAtMs)
                        ON CONFLICT(bucket_id, object_key) DO UPDATE SET
                            hlc = excluded.hlc,
                            origin_node = excluded.origin_node,
                            deleted_at_ms = excluded.deleted_at_ms;
                        """;
                    tombstoneCmd.Parameters.AddWithValue("@bucketId", bucketId);
                    tombstoneCmd.Parameters.AddWithValue("@objectKey", key);
                    tombstoneCmd.Parameters.AddWithValue("@hlc", hlc);
                    tombstoneCmd.Parameters.AddWithValue("@originNode", _nodeId);
                    tombstoneCmd.Parameters.AddWithValue("@deletedAtMs", nowMs);
                    await tombstoneCmd.ExecuteNonQueryAsync(ct);
                }

                _ = await DecrementBlobAndQueueDeleteAsync(conn, tx, blobId, 1, nowMs, ct);
                await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.ObjectDelete, projectId, bucketId, key, blobId, storageKey, null, ct);
                await tx.CommitAsync(ct);
                return new DeletedObjectResult(key, blobId, storageKey, sizeBytes);
            },
            ex => new FileCatalogStorageError($"Failed to delete object '{key}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static FileObjectRecord ReadObject(SqliteDataReader reader)
    {
        var sha256Bytes = (byte[])reader.GetValue(10);
        var sha256Hex = Convert.ToHexStringLower(sha256Bytes);
        string? customMeta = null;
        if (!reader.IsDBNull(12))
        {
            var metaBytes = (byte[])reader.GetValue(12);
            customMeta = Encoding.UTF8.GetString(metaBytes);
        }

        return new FileObjectRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetInt64(9),
            sha256Hex,
            reader.GetString(11),
            customMeta,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(13)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(14)));
    }

    private static string SerializeObjectPutPayload(
        string id,
        string versionId,
        string contentType,
        long sizeBytes,
        string sha256Hex,
        string etag,
        uint? crc32c,
        bool storedRemotely,
        string? customMetaJson,
        long createdAtMs,
        long updatedAtMs)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("id", id);
        writer.WriteString("versionId", versionId);
        writer.WriteString("contentType", contentType);
        writer.WriteNumber("sizeBytes", sizeBytes);
        writer.WriteString("sha256", sha256Hex);
        writer.WriteString("etag", etag);
        if (crc32c is { } crc)
        {
            writer.WriteNumber("crc32c", crc);
        }

        writer.WriteBoolean("storedRemotely", storedRemotely);
        if (customMetaJson is not null)
        {
            writer.WriteString("customMetaJson", customMetaJson);
        }

        writer.WriteNumber("createdAtMs", createdAtMs);
        writer.WriteNumber("updatedAtMs", updatedAtMs);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
