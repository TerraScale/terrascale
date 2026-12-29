using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string FetchJobPrefix = "fetch:";

    public ValueTask<CatalogUnitOutcome> EnsureFetchJobAsync(
        string blobId,
        string storageKey,
        CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await EnqueueFetchJobLockedAsync(conn, tx, blobId, storageKey, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to queue the fetch of blob '{blobId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogObjectLookupOutcome> GetObjectByBlobAsync(
        string blobId,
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
                    WHERE o.blob_id = @blobId AND NOT {ObjectCoveredSql}
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@blobId", blobId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct)
                    ? ReadObject(reader)
                    : new FileCatalogNotFound($"Blob '{blobId}' is not referenced.");
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogUnitOutcome> CompleteFetchAsync(
        string blobId,
        string storageKey,
        CancellationToken cancellationToken)
    {
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using (var jobCmd = conn.CreateCommand())
                {
                    jobCmd.Transaction = tx;
                    jobCmd.CommandText = "DELETE FROM storage_jobs WHERE job_id = @jobId;";
                    jobCmd.Parameters.AddWithValue("@jobId", FetchJobPrefix + blobId);
                    await jobCmd.ExecuteNonQueryAsync(ct);
                }

                long? refCount = null;
                var state = BlobStateLocal;
                await using (var blobCmd = conn.CreateCommand())
                {
                    blobCmd.Transaction = tx;
                    blobCmd.CommandText = "SELECT ref_count, state FROM blobs WHERE blob_id = @blobId LIMIT 1;";
                    blobCmd.Parameters.AddWithValue("@blobId", blobId);
                    await using var reader = await blobCmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        refCount = reader.GetInt64(0);
                        state = reader.GetInt32(1);
                    }
                }

                if (refCount is null)
                {
                    await EnqueueJobLockedAsync(conn, tx, StorageJobKind.DeleteBlob, storageKey, blobId, nowMs, ct);
                }
                else if (refCount <= 0 && state is not (BlobStatePendingDelete or BlobStateDeleting))
                {
                    await using (var markCmd = conn.CreateCommand())
                    {
                        markCmd.Transaction = tx;
                        markCmd.CommandText = "UPDATE blobs SET state = @pending WHERE blob_id = @blobId;";
                        markCmd.Parameters.AddWithValue("@pending", BlobStatePendingDelete);
                        markCmd.Parameters.AddWithValue("@blobId", blobId);
                        await markCmd.ExecuteNonQueryAsync(ct);
                    }

                    await EnqueueJobLockedAsync(conn, tx, StorageJobKind.DeleteBlob, storageKey, blobId, nowMs, ct);
                }

                await tx.CommitAsync(ct);
                if (refCount is null || refCount <= 0)
                {
                    NotifyJobsEnqueued();
                }

                return true;
            },
            ex => new FileCatalogStorageError($"Failed to record the fetch of blob '{blobId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static async ValueTask EnqueueFetchJobLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string blobId,
        string storageKey,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT OR IGNORE INTO storage_jobs (job_id, kind, target_key, payload, attempts, next_attempt_ms, last_error)
            VALUES (@jobId, @kind, @targetKey, @blobId, 0, @nowMs, NULL);
            """;
        cmd.Parameters.AddWithValue("@jobId", FetchJobPrefix + blobId);
        cmd.Parameters.AddWithValue("@kind", (int)StorageJobKind.FetchBlob);
        cmd.Parameters.AddWithValue("@targetKey", storageKey);
        cmd.Parameters.AddWithValue("@blobId", blobId);
        cmd.Parameters.AddWithValue("@nowMs", nowMs);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask DeleteFetchJobLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string blobId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM storage_jobs WHERE job_id = @jobId;";
        cmd.Parameters.AddWithValue("@jobId", FetchJobPrefix + blobId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
