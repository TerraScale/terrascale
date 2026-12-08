using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int MaxOpLogBatchLimit = 10_000;
    private const int HlcLogicalBits = 16;

    public ValueTask<CatalogOpLogOutcome> ListOpLogSinceAsync(
        long afterSeq,
        int limit,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxOpLogBatchLimit);
        return _db.ReadAsync<CatalogOpLogOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT seq, hlc, origin_node, op_kind, project_id, bucket_id, object_key, blob_id, storage_key, payload_json
                    FROM file_oplog
                    WHERE seq > @afterSeq
                    ORDER BY seq ASC
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@afterSeq", afterSeq);
                cmd.Parameters.AddWithValue("@limit", effectiveLimit);
                return await ReadOpLogRecordsAsync(cmd, ct);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogOpLogOutcome> ListOpLogSinceHlcAsync(
        long afterHlc,
        long afterSeq,
        int limit,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxOpLogBatchLimit);
        return _db.ReadAsync<CatalogOpLogOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT seq, hlc, origin_node, op_kind, project_id, bucket_id, object_key, blob_id, storage_key, payload_json
                    FROM file_oplog
                    WHERE hlc > @afterHlc OR (hlc = @afterHlc AND seq > @afterSeq)
                    ORDER BY hlc ASC, seq ASC
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@afterHlc", afterHlc);
                cmd.Parameters.AddWithValue("@afterSeq", afterSeq);
                cmd.Parameters.AddWithValue("@limit", effectiveLimit);
                return await ReadOpLogRecordsAsync(cmd, ct);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> PruneOpLogAsync(
        TimeSpan retention,
        int keepMinRows,
        CancellationToken cancellationToken)
    {
        var safeKeep = Math.Max(0, keepMinRows);
        var safeRetention = retention < TimeSpan.Zero ? TimeSpan.Zero : retention;
        var cutoffMs = (_timeProvider.GetUtcNow() - safeRetention).ToUnixTimeMilliseconds();
        var cutoffHlc = Math.Max(0L, cutoffMs) << HlcLogicalBits;

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                var shouldPruneOpLog = true;
                long? keepBoundarySeq = null;
                if (safeKeep > 0)
                {
                    await using var boundaryCmd = conn.CreateCommand();
                    boundaryCmd.Transaction = tx;
                    boundaryCmd.CommandText =
                        """
                        SELECT seq
                        FROM file_oplog
                        ORDER BY seq DESC
                        LIMIT 1 OFFSET @offset;
                        """;
                    boundaryCmd.Parameters.AddWithValue("@offset", safeKeep - 1);
                    var scalar = await boundaryCmd.ExecuteScalarAsync(ct);
                    if (scalar is null or DBNull)
                    {
                        shouldPruneOpLog = false;
                    }
                    else
                    {
                        keepBoundarySeq = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                    }
                }

                if (shouldPruneOpLog)
                {
                    await using var delCmd = conn.CreateCommand();
                    delCmd.Transaction = tx;
                    if (keepBoundarySeq is { } minKeptSeq)
                    {
                        delCmd.CommandText = "DELETE FROM file_oplog WHERE hlc < @cutoffHlc AND seq < @minKeptSeq;";
                        delCmd.Parameters.AddWithValue("@cutoffHlc", cutoffHlc);
                        delCmd.Parameters.AddWithValue("@minKeptSeq", minKeptSeq);
                    }
                    else
                    {
                        delCmd.CommandText = "DELETE FROM file_oplog WHERE hlc < @cutoffHlc;";
                        delCmd.Parameters.AddWithValue("@cutoffHlc", cutoffHlc);
                    }

                    await delCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var tombCmd = conn.CreateCommand())
                {
                    tombCmd.Transaction = tx;
                    tombCmd.CommandText = "DELETE FROM object_tombstones WHERE deleted_at_ms < @cutoffMs;";
                    tombCmd.Parameters.AddWithValue("@cutoffMs", cutoffMs);
                    await tombCmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to prune file oplog: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> ApplyRemoteOpAsync(
        FileOpLogRecord op,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(op);
        _ = _clock.Observe(op.Hlc);
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using (var dupCmd = conn.CreateCommand())
                {
                    dupCmd.Transaction = tx;
                    dupCmd.CommandText = "SELECT 1 FROM file_oplog WHERE hlc = @hlc AND origin_node = @originNode LIMIT 1;";
                    dupCmd.Parameters.AddWithValue("@hlc", op.Hlc);
                    dupCmd.Parameters.AddWithValue("@originNode", op.OriginNode);
                    var exists = await dupCmd.ExecuteScalarAsync(ct);
                    if (exists is not null and not DBNull)
                    {
                        await tx.CommitAsync(ct);
                        return true;
                    }
                }

                string? applyError = null;
                switch (op.Kind)
                {
                    case FileOpKind.BucketPut:
                        applyError = await ApplyRemoteBucketPutAsync(conn, tx, op, nowMs, ct);
                        break;
                    case FileOpKind.BucketDelete:
                        _ = await DeleteBucketContentsLockedAsync(conn, tx, op.BucketId, nowMs, ct);
                        break;
                    case FileOpKind.ObjectPut:
                        applyError = await ApplyRemoteObjectPutAsync(conn, tx, op, nowMs, ct);
                        break;
                    case FileOpKind.ObjectDelete:
                        await ApplyRemoteObjectDeleteAsync(conn, tx, op, nowMs, ct);
                        break;
                    case FileOpKind.ProjectPurge:
                        await DeleteProjectContentsLockedAsync(conn, tx, op.ProjectId, nowMs, ct);
                        break;
                    default:
                        applyError = $"Unsupported file op kind: {(int)op.Kind}.";
                        break;
                }

                if (applyError is not null)
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogStorageError(applyError);
                }

                await AppendOpLogAsync(
                    conn,
                    tx,
                    op.Hlc,
                    op.OriginNode,
                    op.Kind,
                    op.ProjectId,
                    op.BucketId,
                    op.ObjectKey,
                    op.BlobId,
                    op.StorageKey,
                    op.PayloadJson,
                    ct);
                await tx.CommitAsync(ct);
                ClearCatalogCachesLocked();
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to apply remote file op {op.Seq}: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static async ValueTask<List<FileOpLogRecord>> ReadOpLogRecordsAsync(
        SqliteCommand cmd,
        CancellationToken cancellationToken)
    {
        var items = new List<FileOpLogRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new FileOpLogRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                (FileOpKind)reader.GetInt32(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return items;
    }

    private static int CompareVersion(long leftHlc, string leftOriginNode, long rightHlc, string rightOriginNode)
    {
        var cmp = leftHlc.CompareTo(rightHlc);
        return cmp != 0 ? cmp : string.CompareOrdinal(leftOriginNode, rightOriginNode);
    }

    private static async ValueTask<(bool Found, long Hlc, string OriginNode)> ReadTombstoneLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        string objectKey,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT hlc, origin_node FROM object_tombstones WHERE bucket_id = @bucketId AND object_key = @key LIMIT 1;";
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@key", objectKey);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (true, reader.GetInt64(0), reader.GetString(1))
            : (false, 0L, string.Empty);
    }

    private static async ValueTask<string?> ApplyRemoteBucketPutAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        long fallbackNowMs,
        CancellationToken cancellationToken)
    {
        if (op.PayloadJson is not { Length: > 0 })
        {
            return "Remote BucketPut operation is missing payload JSON.";
        }

        string? name;
        long createdAtMs;
        try
        {
            using var doc = JsonDocument.Parse(op.PayloadJson);
            var root = doc.RootElement;
            name = root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()
                : null;
            createdAtMs = root.TryGetProperty("createdAtMs", out var createdEl) && createdEl.TryGetInt64(out var parsedCreated)
                ? parsedCreated
                : fallbackNowMs;
        }
        catch (JsonException ex)
        {
            return $"Invalid BucketPut payload JSON: {ex.Message}";
        }

        if (name is not { Length: > 0 })
        {
            return "Remote BucketPut payload is missing bucket name.";
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT OR IGNORE INTO buckets (id, project_id, name, object_count, total_bytes, created_at_ms)
            VALUES (@id, @projectId, @name, 0, 0, @createdAtMs);
            """;
        cmd.Parameters.AddWithValue("@id", op.BucketId);
        cmd.Parameters.AddWithValue("@projectId", op.ProjectId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@createdAtMs", createdAtMs);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return null;
    }

    private async ValueTask<string?> ApplyRemoteObjectPutAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        long fallbackNowMs,
        CancellationToken cancellationToken)
    {
        if (op.ObjectKey is not { Length: > 0 } objectKey
            || op.BlobId is not { Length: > 0 } blobId
            || op.StorageKey is not { Length: > 0 } storageKey
            || op.PayloadJson is not { Length: > 0 })
        {
            return "Remote ObjectPut operation is missing required fields.";
        }

        string id;
        string versionId;
        string contentType;
        long sizeBytes;
        string sha256Hex;
        string etag;
        long? crc32c;
        bool storedRemotely;
        string? customMetaJson;
        long createdAtMs;
        long updatedAtMs;
        try
        {
            using var doc = JsonDocument.Parse(op.PayloadJson);
            var root = doc.RootElement;
            id = ReadJsonString(root, "id") ?? Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
            versionId = ReadJsonString(root, "versionId") ?? id;
            contentType = ReadJsonString(root, "contentType") ?? "application/octet-stream";
            sizeBytes = root.TryGetProperty("sizeBytes", out var sizeEl) && sizeEl.TryGetInt64(out var parsedSize) ? Math.Max(0L, parsedSize) : 0L;
            sha256Hex = ReadJsonString(root, "sha256") ?? string.Empty;
            etag = ReadJsonString(root, "etag") ?? $"\"{sha256Hex}\"";
            crc32c = root.TryGetProperty("crc32c", out var crcEl) && crcEl.TryGetInt64(out var parsedCrc) ? parsedCrc : null;
            storedRemotely = root.TryGetProperty("storedRemotely", out var remoteEl) && remoteEl.ValueKind == JsonValueKind.True;
            customMetaJson = ReadJsonString(root, "customMetaJson");
            createdAtMs = root.TryGetProperty("createdAtMs", out var createdEl) && createdEl.TryGetInt64(out var parsedCreated) ? parsedCreated : fallbackNowMs;
            updatedAtMs = root.TryGetProperty("updatedAtMs", out var updatedEl) && updatedEl.TryGetInt64(out var parsedUpdated) ? parsedUpdated : fallbackNowMs;
        }
        catch (JsonException ex)
        {
            return $"Invalid ObjectPut payload JSON: {ex.Message}";
        }

        await using (var bucketCheck = conn.CreateCommand())
        {
            bucketCheck.Transaction = tx;
            bucketCheck.CommandText = "SELECT 1 FROM buckets WHERE id = @bucketId LIMIT 1;";
            bucketCheck.Parameters.AddWithValue("@bucketId", op.BucketId);
            if (await bucketCheck.ExecuteScalarAsync(cancellationToken) is null or DBNull)
            {
                return $"Bucket '{op.BucketId}' not yet replicated.";
            }
        }

        var (hasTombstone, tombHlc, tombNode) = await ReadTombstoneLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
        if (hasTombstone && CompareVersion(op.Hlc, op.OriginNode, tombHlc, tombNode) <= 0)
        {
            return null;
        }

        string? existingBlobId = null;
        long existingHlc = 0;
        var existingOriginNode = string.Empty;
        await using (var existingCmd = conn.CreateCommand())
        {
            existingCmd.Transaction = tx;
            existingCmd.CommandText = "SELECT blob_id, hlc, origin_node FROM objects WHERE bucket_id = @bucketId AND object_key = @key LIMIT 1;";
            existingCmd.Parameters.AddWithValue("@bucketId", op.BucketId);
            existingCmd.Parameters.AddWithValue("@key", objectKey);
            await using var reader = await existingCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                existingBlobId = reader.GetString(0);
                existingHlc = reader.GetInt64(1);
                existingOriginNode = reader.GetString(2);
            }
        }

        if (existingBlobId is not null && CompareVersion(op.Hlc, op.OriginNode, existingHlc, existingOriginNode) <= 0)
        {
            return null;
        }

        var sha256Bytes = ParseSha256Bytes(sha256Hex);
        var customMetaBytes = customMetaJson is not null ? Encoding.UTF8.GetBytes(customMetaJson) : null;
        var sameBlob = existingBlobId is not null && string.Equals(existingBlobId, blobId, StringComparison.Ordinal);

        await using (var blobCmd = conn.CreateCommand())
        {
            blobCmd.Transaction = tx;
            blobCmd.CommandText =
                """
                INSERT INTO blobs (blob_id, project_id, storage_key, sha256, crc32c, size_bytes, state, ref_count, created_at_ms)
                VALUES (@blobId, @projectId, @storageKey, @sha256, @crc32c, @sizeBytes, @state, 1, @createdAtMs)
                ON CONFLICT(blob_id) DO UPDATE SET
                    ref_count = ref_count + @refDelta,
                    state = excluded.state;
                """;
            blobCmd.Parameters.AddWithValue("@blobId", blobId);
            blobCmd.Parameters.AddWithValue("@projectId", op.ProjectId);
            blobCmd.Parameters.AddWithValue("@storageKey", storageKey);
            blobCmd.Parameters.AddWithValue("@sha256", sha256Bytes);
            blobCmd.Parameters.AddWithValue("@crc32c", crc32c is { } crcVal ? crcVal : DBNull.Value);
            blobCmd.Parameters.AddWithValue("@sizeBytes", sizeBytes);
            blobCmd.Parameters.AddWithValue("@state", storedRemotely ? BlobStateRemote : BlobStateLocal);
            blobCmd.Parameters.AddWithValue("@createdAtMs", createdAtMs);
            blobCmd.Parameters.AddWithValue("@refDelta", sameBlob ? 0 : 1);
            await blobCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var cancelDeleteCmd = conn.CreateCommand())
        {
            cancelDeleteCmd.Transaction = tx;
            cancelDeleteCmd.CommandText = "DELETE FROM storage_jobs WHERE kind = 1 AND payload = @blobId;";
            cancelDeleteCmd.Parameters.AddWithValue("@blobId", blobId);
            await cancelDeleteCmd.ExecuteNonQueryAsync(cancellationToken);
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
            objCmd.Parameters.AddWithValue("@bucketId", op.BucketId);
            objCmd.Parameters.AddWithValue("@objectKey", objectKey);
            objCmd.Parameters.AddWithValue("@id", id);
            objCmd.Parameters.AddWithValue("@versionId", versionId);
            objCmd.Parameters.AddWithValue("@blobId", blobId);
            objCmd.Parameters.AddWithValue("@contentType", contentType);
            objCmd.Parameters.AddWithValue("@sizeBytes", sizeBytes);
            objCmd.Parameters.AddWithValue("@sha256", sha256Bytes);
            objCmd.Parameters.AddWithValue("@etag", etag);
            objCmd.Parameters.AddWithValue("@customMeta", customMetaBytes is null ? DBNull.Value : customMetaBytes);
            objCmd.Parameters.AddWithValue("@createdAtMs", createdAtMs);
            objCmd.Parameters.AddWithValue("@updatedAtMs", updatedAtMs);
            objCmd.Parameters.AddWithValue("@hlc", op.Hlc);
            objCmd.Parameters.AddWithValue("@originNode", op.OriginNode);
            await objCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (hasTombstone)
        {
            await using var clearTombstoneCmd = conn.CreateCommand();
            clearTombstoneCmd.Transaction = tx;
            clearTombstoneCmd.CommandText = "DELETE FROM object_tombstones WHERE bucket_id = @bucketId AND object_key = @key;";
            clearTombstoneCmd.Parameters.AddWithValue("@bucketId", op.BucketId);
            clearTombstoneCmd.Parameters.AddWithValue("@key", objectKey);
            await clearTombstoneCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (existingBlobId is not null && !sameBlob)
        {
            _ = await DecrementBlobAndQueueDeleteAsync(conn, tx, existingBlobId, 1, fallbackNowMs, cancellationToken);
        }

        return null;
    }

    private async ValueTask ApplyRemoteObjectDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FileOpLogRecord op,
        long nowMs,
        CancellationToken cancellationToken)
    {
        if (op.ObjectKey is not { Length: > 0 } objectKey)
        {
            return;
        }

        var (hasTombstone, tombHlc, tombNode) = await ReadTombstoneLockedAsync(conn, tx, op.BucketId, objectKey, cancellationToken);
        if (hasTombstone && CompareVersion(op.Hlc, op.OriginNode, tombHlc, tombNode) <= 0)
        {
            return;
        }

        string? blobId = null;
        long existingHlc = 0;
        var existingOriginNode = string.Empty;
        await using (var findCmd = conn.CreateCommand())
        {
            findCmd.Transaction = tx;
            findCmd.CommandText = "SELECT blob_id, hlc, origin_node FROM objects WHERE bucket_id = @bucketId AND object_key = @key LIMIT 1;";
            findCmd.Parameters.AddWithValue("@bucketId", op.BucketId);
            findCmd.Parameters.AddWithValue("@key", objectKey);
            await using var reader = await findCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                blobId = reader.GetString(0);
                existingHlc = reader.GetInt64(1);
                existingOriginNode = reader.GetString(2);
            }
        }

        if (blobId is not null)
        {
            if (CompareVersion(op.Hlc, op.OriginNode, existingHlc, existingOriginNode) <= 0)
            {
                return;
            }

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM objects WHERE bucket_id = @bucketId AND object_key = @key;";
                delCmd.Parameters.AddWithValue("@bucketId", op.BucketId);
                delCmd.Parameters.AddWithValue("@key", objectKey);
                await delCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            _ = await DecrementBlobAndQueueDeleteAsync(conn, tx, blobId, 1, nowMs, cancellationToken);
        }

        await using var tombstoneCmd = conn.CreateCommand();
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
        tombstoneCmd.Parameters.AddWithValue("@bucketId", op.BucketId);
        tombstoneCmd.Parameters.AddWithValue("@objectKey", objectKey);
        tombstoneCmd.Parameters.AddWithValue("@hlc", op.Hlc);
        tombstoneCmd.Parameters.AddWithValue("@originNode", op.OriginNode);
        tombstoneCmd.Parameters.AddWithValue("@deletedAtMs", nowMs);
        await tombstoneCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? ReadJsonString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
