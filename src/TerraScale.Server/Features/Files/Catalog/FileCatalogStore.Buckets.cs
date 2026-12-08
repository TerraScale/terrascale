using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    public async ValueTask<CatalogBucketCreateOutcome> CreateBucketAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new FileCatalogValidation("Project ID is required.");
        }

        var trimmed = (name ?? string.Empty).Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new FileCatalogValidation("Bucket name must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        var now = _timeProvider.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var id = Ulid.NewUlid(now).ToString();
        var hlc = _clock.Next();
        var payloadJson = SerializeBucketPutPayload(trimmed, nowMs);

        return await _db.WriteAsync<CatalogBucketCreateOutcome>(
            async (conn, tx, ct) =>
            {
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        """
                        INSERT INTO buckets (id, project_id, name, object_count, total_bytes, created_at_ms)
                        VALUES (@id, @projectId, @name, 0, 0, @createdAtMs);
                        """;
                    cmd.Parameters.AddWithValue("@id", id);
                    cmd.Parameters.AddWithValue("@projectId", projectId);
                    cmd.Parameters.AddWithValue("@name", trimmed);
                    cmd.Parameters.AddWithValue("@createdAtMs", nowMs);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.BucketPut, projectId, id, null, null, null, payloadJson, ct);
                await tx.CommitAsync(ct);
                var record = new FileBucketRecord(id, projectId, trimmed, 0, 0, DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
                OnBucketCreatedLocked(record);
                return record;
            },
            ex => FileCatalogDb.IsUniqueViolation(ex)
                ? new FileCatalogConflict($"Bucket '{trimmed}' already exists.")
                : new FileCatalogStorageError($"Failed to create bucket '{trimmed}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogBucketLookupOutcome> GetBucketByNameAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogBucketLookupOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT id, project_id, name, object_count, total_bytes, created_at_ms
                    FROM buckets
                    WHERE project_id = @projectId AND name = @name
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.Parameters.AddWithValue("@name", name);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct)
                    ? ReadBucket(reader)
                    : new FileCatalogNotFound($"Bucket '{name}' not found.");
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogBucketLookupOutcome> GetBucketByIdAsync(
        string bucketId,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogBucketLookupOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT id, project_id, name, object_count, total_bytes, created_at_ms
                    FROM buckets
                    WHERE id = @id
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@id", bucketId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct)
                    ? ReadBucket(reader)
                    : new FileCatalogNotFound($"Bucket '{bucketId}' not found.");
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogBucketPageOutcome> ListBucketsAsync(
        string projectId,
        int limit,
        string? afterNameCursor,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = Math.Clamp(limit, 1, CursorPagination.MaxLimit);
        var afterName = ResolveCursorKey(afterNameCursor, out _);
        return _db.ReadAsync<CatalogBucketPageOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = afterName is { Length: > 0 }
                    ? """
                      SELECT id, project_id, name, object_count, total_bytes, created_at_ms
                      FROM buckets
                      WHERE project_id = @projectId AND name > @afterName
                      ORDER BY name ASC
                      LIMIT @limitPlusOne;
                      """
                    : """
                      SELECT id, project_id, name, object_count, total_bytes, created_at_ms
                      FROM buckets
                      WHERE project_id = @projectId
                      ORDER BY name ASC
                      LIMIT @limitPlusOne;
                      """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                if (afterName is { Length: > 0 })
                {
                    cmd.Parameters.AddWithValue("@afterName", afterName);
                }

                cmd.Parameters.AddWithValue("@limitPlusOne", effectiveLimit + 1);
                var items = new List<FileBucketRecord>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(ReadBucket(reader));
                }

                string? nextCursor = null;
                if (items.Count > effectiveLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = EncodeKeyCursor(items[^1].Name);
                }

                return new FileBucketListPage(items, nextCursor);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogBucketPageOutcome> ListAllBucketsAsync(
        string projectId,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogBucketPageOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT id, project_id, name, object_count, total_bytes, created_at_ms
                    FROM buckets
                    WHERE project_id = @projectId
                    ORDER BY name ASC;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                var items = new List<FileBucketRecord>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(ReadBucket(reader));
                }

                return new FileBucketListPage(items, null);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogBucketDeleteOutcome> DeleteBucketAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken)
    {
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var hlc = _clock.Next();
        return _db.WriteAsync<CatalogBucketDeleteOutcome>(
            async (conn, tx, ct) =>
            {
                string? bucketId = null;
                string? bucketName = null;
                await using (var findCmd = conn.CreateCommand())
                {
                    findCmd.Transaction = tx;
                    findCmd.CommandText = "SELECT id, name FROM buckets WHERE project_id = @projectId AND name = @name LIMIT 1;";
                    findCmd.Parameters.AddWithValue("@projectId", projectId);
                    findCmd.Parameters.AddWithValue("@name", name);
                    await using var reader = await findCmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        bucketId = reader.GetString(0);
                        bucketName = reader.GetString(1);
                    }
                }

                if (bucketId is null || bucketName is null)
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogNotFound($"Bucket '{name}' not found.");
                }

                var queued = await DeleteBucketContentsLockedAsync(conn, tx, bucketId, nowMs, ct);
                await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.BucketDelete, projectId, bucketId, null, null, null, null, ct);
                await tx.CommitAsync(ct);
                OnBucketDeletedLocked(projectId, bucketId, bucketName);
                return new DeletedBucketResult(bucketId, bucketName, queued);
            },
            ex => new FileCatalogStorageError($"Failed to delete bucket '{name}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public async ValueTask<CatalogUnitOutcome> DeleteProjectFilesAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        var bucketIdsResult = await _db.ReadAsync<(List<string> Ids, string? Error)>(
            async (conn, ct) =>
            {
                var ids = new List<string>();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id FROM buckets WHERE project_id = @projectId ORDER BY id ASC;";
                cmd.Parameters.AddWithValue("@projectId", projectId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(reader.GetString(0));
                }

                return (ids, null);
            },
            msg => ([], msg),
            cancellationToken);

        if (bucketIdsResult.Error is not null)
        {
            return new FileCatalogStorageError(bucketIdsResult.Error);
        }

        var bucketIds = bucketIdsResult.Ids;
        var anyJobsQueued = false;
        for (var i = 0; i < bucketIds.Count; i++)
        {
            var bucketId = bucketIds[i];
            var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            var bucketQueuedJobs = false;
            var bucketOutcome = await _db.WriteAsync<CatalogUnitOutcome>(
                async (conn, tx, ct) =>
                {
                    var queued = await DeleteBucketContentsLockedAsync(conn, tx, bucketId, nowMs, ct);
                    bucketQueuedJobs = queued > 0;
                    await tx.CommitAsync(ct);
                    InvalidateProjectCachesLocked(projectId);
                    return true;
                },
                ex => new FileCatalogStorageError($"Failed to delete bucket '{bucketId}' for project '{projectId}': {ex.Message}"),
                msg => new FileCatalogStorageError(msg),
                cancellationToken);
            var bucketError = bucketOutcome switch
            {
                bool => false,
                FileCatalogStorageError => true,
            };
            if (bucketError)
            {
                if (anyJobsQueued)
                {
                    NotifyJobsEnqueued();
                }

                return bucketOutcome;
            }

            if (bucketQueuedJobs)
            {
                anyJobsQueued = true;
            }
        }

        var finalNowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var hlc = _clock.Next();
        var finalQueuedJobs = false;
        var finalOutcome = await _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                finalQueuedJobs = await CleanupProjectTailLockedAsync(conn, tx, projectId, finalNowMs, ct);
                await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.ProjectPurge, projectId, string.Empty, null, null, null, null, ct);
                await tx.CommitAsync(ct);
                InvalidateProjectCachesLocked(projectId);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to delete files for project '{projectId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

        if (anyJobsQueued || finalQueuedJobs)
        {
            NotifyJobsEnqueued();
        }

        return finalOutcome;
    }

    private async ValueTask<int> DeleteBucketContentsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string bucketId,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var blobRefs = new List<(string BlobId, int Count)>();
        await using (var blobsCmd = conn.CreateCommand())
        {
            blobsCmd.Transaction = tx;
            blobsCmd.CommandText = "SELECT blob_id, COUNT(*) FROM objects WHERE bucket_id = @bucketId GROUP BY blob_id;";
            blobsCmd.Parameters.AddWithValue("@bucketId", bucketId);
            await using var reader = await blobsCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                blobRefs.Add((reader.GetString(0), reader.GetInt32(1)));
            }
        }

        var multiparts = new List<(string StorageKey, string S3UploadId)>();
        await using (var mpCmd = conn.CreateCommand())
        {
            mpCmd.Transaction = tx;
            mpCmd.CommandText = "SELECT storage_key, s3_upload_id FROM multipart_uploads WHERE bucket_id = @bucketId;";
            mpCmd.Parameters.AddWithValue("@bucketId", bucketId);
            await using var reader = await mpCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                multiparts.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        await using (var delObjCmd = conn.CreateCommand())
        {
            delObjCmd.Transaction = tx;
            delObjCmd.CommandText = "DELETE FROM objects WHERE bucket_id = @bucketId;";
            delObjCmd.Parameters.AddWithValue("@bucketId", bucketId);
            await delObjCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var queued = 0;
        for (var i = 0; i < blobRefs.Count; i++)
        {
            if (await DecrementBlobAndQueueDeleteAsync(conn, tx, blobRefs[i].BlobId, blobRefs[i].Count, nowMs, cancellationToken))
            {
                queued++;
            }
        }

        for (var i = 0; i < multiparts.Count; i++)
        {
            await EnqueueJobLockedAsync(conn, tx, StorageJobKind.AbortMultipart, multiparts[i].StorageKey, multiparts[i].S3UploadId, nowMs, cancellationToken);
        }

        await using (var delTombstonesCmd = conn.CreateCommand())
        {
            delTombstonesCmd.Transaction = tx;
            delTombstonesCmd.CommandText = "DELETE FROM object_tombstones WHERE bucket_id = @bucketId;";
            delTombstonesCmd.Parameters.AddWithValue("@bucketId", bucketId);
            await delTombstonesCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var delBucketCmd = conn.CreateCommand())
        {
            delBucketCmd.Transaction = tx;
            delBucketCmd.CommandText = "DELETE FROM buckets WHERE id = @bucketId;";
            delBucketCmd.Parameters.AddWithValue("@bucketId", bucketId);
            await delBucketCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return queued;
    }

    private async ValueTask DeleteProjectContentsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var bucketIds = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id FROM buckets WHERE project_id = @projectId;";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                bucketIds.Add(reader.GetString(0));
            }
        }

        for (var i = 0; i < bucketIds.Count; i++)
        {
            _ = await DeleteBucketContentsLockedAsync(conn, tx, bucketIds[i], nowMs, cancellationToken);
        }

        _ = await CleanupProjectTailLockedAsync(conn, tx, projectId, nowMs, cancellationToken);
    }

    private async ValueTask<bool> CleanupProjectTailLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var unreferencedBlobs = new List<(string BlobId, string StorageKey)>();
        await using (var orphanCmd = conn.CreateCommand())
        {
            orphanCmd.Transaction = tx;
            orphanCmd.CommandText = "SELECT blob_id, storage_key FROM blobs WHERE project_id = @projectId AND ref_count <= 0 AND state <> @pending;";
            orphanCmd.Parameters.AddWithValue("@projectId", projectId);
            orphanCmd.Parameters.AddWithValue("@pending", BlobStatePendingDelete);
            await using var reader = await orphanCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                unreferencedBlobs.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        for (var i = 0; i < unreferencedBlobs.Count; i++)
        {
            var (blobId, storageKey) = unreferencedBlobs[i];
            await using (var markCmd = conn.CreateCommand())
            {
                markCmd.Transaction = tx;
                markCmd.CommandText = "UPDATE blobs SET state = @pending WHERE blob_id = @blobId;";
                markCmd.Parameters.AddWithValue("@pending", BlobStatePendingDelete);
                markCmd.Parameters.AddWithValue("@blobId", blobId);
                await markCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await EnqueueJobLockedAsync(conn, tx, StorageJobKind.DeleteBlob, storageKey, blobId, nowMs, cancellationToken);
        }

        await using var delStatsCmd = conn.CreateCommand();
        delStatsCmd.Transaction = tx;
        delStatsCmd.CommandText = "DELETE FROM project_storage_stats WHERE project_id = @projectId;";
        delStatsCmd.Parameters.AddWithValue("@projectId", projectId);
        await delStatsCmd.ExecuteNonQueryAsync(cancellationToken);
        return unreferencedBlobs.Count > 0;
    }

    private static FileBucketRecord ReadBucket(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)));

    private static string SerializeBucketPutPayload(string name, long createdAtMs)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteNumber("createdAtMs", createdAtMs);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
