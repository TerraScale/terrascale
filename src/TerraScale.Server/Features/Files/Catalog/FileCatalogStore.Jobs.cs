using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int MaxJobBatchLimit = 10_000;
    private const int MaxJobErrorLength = 1024;
    private const int BaseRetryDelaySeconds = 5;
    private const int MaxRetryDelaySeconds = 3600;

    public ValueTask<CatalogUnitOutcome> EnqueueJobAsync(
        StorageJobKind kind,
        string targetKey,
        string? payload,
        CancellationToken cancellationToken)
    {
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await EnqueueJobLockedAsync(conn, tx, kind, targetKey, payload, nowMs, ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to enqueue storage job for '{targetKey}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogJobsOutcome> ListDueJobsAsync(
        StorageJobKind kind,
        int limit,
        CancellationToken cancellationToken)
    {
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var effectiveLimit = Math.Clamp(limit, 1, MaxJobBatchLimit);
        return _db.ReadAsync<CatalogJobsOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT job_id, kind, target_key, payload, attempts, next_attempt_ms, last_error
                    FROM storage_jobs
                    WHERE kind = @kind AND next_attempt_ms <= @nowMs
                    ORDER BY next_attempt_ms ASC
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@kind", (int)kind);
                cmd.Parameters.AddWithValue("@nowMs", nowMs);
                cmd.Parameters.AddWithValue("@limit", effectiveLimit);
                var items = new List<StorageJobRecord>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(new StorageJobRecord(
                        reader.GetString(0),
                        (StorageJobKind)reader.GetInt32(1),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.GetInt32(4),
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
                        reader.IsDBNull(6) ? null : reader.GetString(6)));
                }

                return items;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> CompleteJobAsync(
        string jobId,
        CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM storage_jobs WHERE job_id = @jobId;";
                cmd.Parameters.AddWithValue("@jobId", jobId);
                await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to complete storage job '{jobId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogUnitOutcome> CompleteJobsBatchAsync(
        IReadOnlyList<string> jobIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        if (jobIds.Count == 0)
        {
            return ValueTask.FromResult<CatalogUnitOutcome>(true);
        }

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM storage_jobs WHERE job_id = @jobId;";
                var idParam = cmd.Parameters.Add(new SqliteParameter("@jobId", string.Empty));
                for (var i = 0; i < jobIds.Count; i++)
                {
                    idParam.Value = jobIds[i];
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to complete storage job batch: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> RescheduleJobAsync(
        StorageJobRecord job,
        string error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var nextAttempts = job.Attempts + 1;
        var shift = Math.Clamp(nextAttempts - 1, 0, 10);
        var delaySeconds = Math.Min(MaxRetryDelaySeconds, BaseRetryDelaySeconds << shift);
        var nextAttemptMs = _timeProvider.GetUtcNow().AddSeconds(delaySeconds).ToUnixTimeMilliseconds();
        var trimmedError = error.Length > MaxJobErrorLength ? error[..MaxJobErrorLength] : error;

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    UPDATE storage_jobs
                    SET attempts = @attempts,
                        next_attempt_ms = @nextAttemptMs,
                        last_error = @lastError
                    WHERE job_id = @jobId;
                    """;
                cmd.Parameters.AddWithValue("@attempts", nextAttempts);
                cmd.Parameters.AddWithValue("@nextAttemptMs", nextAttemptMs);
                cmd.Parameters.AddWithValue("@lastError", trimmedError);
                cmd.Parameters.AddWithValue("@jobId", job.JobId);
                await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to reschedule storage job '{job.JobId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<long> CountPendingJobsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM storage_jobs;";
                var scalar = await cmd.ExecuteScalarAsync(ct);
                return scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            },
            msg =>
            {
                LogCatalogReadWarning(_logger, nameof(CountPendingJobsAsync), msg);
                return 0L;
            },
            cancellationToken);

    public ValueTask<CatalogUnitOutcome> CleanupOrphanBlobsAsync(
        IReadOnlyList<string> deletedBlobStorageKeys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deletedBlobStorageKeys);
        if (deletedBlobStorageKeys.Count == 0)
        {
            return ValueTask.FromResult<CatalogUnitOutcome>(true);
        }

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    DELETE FROM blobs
                    WHERE storage_key = @storageKey AND state = @pending AND ref_count <= 0;
                    """;
                cmd.Parameters.AddWithValue("@pending", BlobStatePendingDelete);
                var keyParam = cmd.Parameters.Add(new SqliteParameter("@storageKey", string.Empty));
                for (var i = 0; i < deletedBlobStorageKeys.Count; i++)
                {
                    keyParam.Value = deletedBlobStorageKeys[i];
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to clean up orphan blobs: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogJobsOutcome> ClaimDeleteJobsAsync(
        IReadOnlyList<StorageJobRecord> jobs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return _db.WriteAsync<CatalogJobsOutcome>(
            async (conn, tx, ct) =>
            {
                var claimed = new List<StorageJobRecord>(jobs.Count);
                await using var jobCmd = conn.CreateCommand();
                jobCmd.Transaction = tx;
                jobCmd.CommandText = "SELECT 1 FROM storage_jobs WHERE job_id = @jobId LIMIT 1;";
                var jobId = jobCmd.Parameters.Add(new SqliteParameter("@jobId", string.Empty));
                await using var blobCmd = conn.CreateCommand();
                blobCmd.Transaction = tx;
                blobCmd.CommandText = "SELECT ref_count, state FROM blobs WHERE blob_id = @blobId OR storage_key = @storageKey;";
                var blobId = blobCmd.Parameters.Add(new SqliteParameter("@blobId", string.Empty));
                var storageKey = blobCmd.Parameters.Add(new SqliteParameter("@storageKey", string.Empty));
                await using var dropCmd = conn.CreateCommand();
                dropCmd.Transaction = tx;
                dropCmd.CommandText = "DELETE FROM storage_jobs WHERE job_id = @jobId;";
                var dropId = dropCmd.Parameters.Add(new SqliteParameter("@jobId", string.Empty));
                await using var forgetCmd = conn.CreateCommand();
                forgetCmd.Transaction = tx;
                forgetCmd.CommandText = "DELETE FROM blobs WHERE storage_key = @storageKey AND ref_count <= 0;";
                var forgetKey = forgetCmd.Parameters.Add(new SqliteParameter("@storageKey", string.Empty));
                await using var markCmd = conn.CreateCommand();
                markCmd.Transaction = tx;
                markCmd.CommandText = "UPDATE blobs SET state = @deleting WHERE storage_key = @storageKey;";
                markCmd.Parameters.AddWithValue("@deleting", BlobStateDeleting);
                var markKey = markCmd.Parameters.Add(new SqliteParameter("@storageKey", string.Empty));
                for (var i = 0; i < jobs.Count; i++)
                {
                    var job = jobs[i];
                    jobId.Value = job.JobId;
                    if (await jobCmd.ExecuteScalarAsync(ct) is null)
                    {
                        continue;
                    }

                    dropId.Value = job.JobId;
                    if (!IsCatalogOwnedStorageKey(job.TargetKey))
                    {
                        forgetKey.Value = job.TargetKey;
                        await forgetCmd.ExecuteNonQueryAsync(ct);
                        await dropCmd.ExecuteNonQueryAsync(ct);
                        continue;
                    }

                    blobId.Value = job.Payload ?? string.Empty;
                    storageKey.Value = job.TargetKey;
                    var referenced = false;
                    await using (var reader = await blobCmd.ExecuteReaderAsync(ct))
                    {
                        while (await reader.ReadAsync(ct))
                        {
                            referenced |= reader.GetInt64(0) > 0 || reader.GetInt32(1) is not (BlobStatePendingDelete or BlobStateDeleting);
                        }
                    }

                    if (referenced)
                    {
                        await dropCmd.ExecuteNonQueryAsync(ct);
                        continue;
                    }

                    markKey.Value = job.TargetKey;
                    await markCmd.ExecuteNonQueryAsync(ct);
                    claimed.Add(job);
                }

                await tx.CommitAsync(ct);
                return claimed;
            },
            ex => new FileCatalogStorageError($"Failed to claim blob delete jobs: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static bool IsCatalogOwnedStorageKey(string storageKey)
    {
        var parts = storageKey.Split('/');
        return parts.Length == 3 && string.Equals(parts[0], "blobs", StringComparison.Ordinal) && parts[1].Length > 0 && parts[2].Length > 0;
    }

    public ValueTask<CatalogUnitOutcome> CompleteDeleteJobsAndCleanupBlobsAsync(
        IReadOnlyList<string> jobIds,
        IReadOnlyList<string> storageKeys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        ArgumentNullException.ThrowIfNull(storageKeys);
        if (jobIds.Count == 0 && storageKeys.Count == 0)
        {
            return ValueTask.FromResult<CatalogUnitOutcome>(true);
        }

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                if (jobIds.Count > 0)
                {
                    await using var jobCmd = conn.CreateCommand();
                    jobCmd.Transaction = tx;
                    jobCmd.CommandText = "DELETE FROM storage_jobs WHERE job_id = @jobId;";
                    var idParam = jobCmd.Parameters.Add(new SqliteParameter("@jobId", string.Empty));
                    for (var i = 0; i < jobIds.Count; i++)
                    {
                        idParam.Value = jobIds[i];
                        await jobCmd.ExecuteNonQueryAsync(ct);
                    }
                }

                if (storageKeys.Count > 0)
                {
                    await using var blobCmd = conn.CreateCommand();
                    blobCmd.Transaction = tx;
                    blobCmd.CommandText =
                        """
                        DELETE FROM blobs
                        WHERE storage_key = @storageKey AND state = @deleting AND ref_count <= 0;
                        """;
                    blobCmd.Parameters.AddWithValue("@deleting", BlobStateDeleting);
                    var keyParam = blobCmd.Parameters.Add(new SqliteParameter("@storageKey", string.Empty));
                    for (var i = 0; i < storageKeys.Count; i++)
                    {
                        keyParam.Value = storageKeys[i];
                        await blobCmd.ExecuteNonQueryAsync(ct);
                    }
                }

                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to complete delete jobs and clean up orphan blobs: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }
}
