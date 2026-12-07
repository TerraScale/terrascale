using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int MaxEvictionBatchLimit = 10_000;

    private readonly Lock _touchLock = new();
    private Dictionary<string, long> _pendingTouches = new(StringComparer.Ordinal);

    public ValueTask<CatalogCacheLookupOutcome> TryGetCachedBlobAsync(
        string blobId,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogCacheLookupOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT blob_id, storage_key, local_path, size_bytes, last_accessed_ms, pin_count
                    FROM local_cache
                    WHERE blob_id = @blobId
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@blobId", blobId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    return new FileCatalogNotFound($"Cached blob '{blobId}' not found.");
                }

                var lastAccessedMs = reader.GetInt64(4);
                lock (_touchLock)
                {
                    if (_pendingTouches.TryGetValue(blobId, out var pendingMs) && pendingMs > lastAccessedMs)
                    {
                        lastAccessedMs = pendingMs;
                    }
                }

                return new LocalCacheRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    DateTimeOffset.FromUnixTimeMilliseconds(lastAccessedMs),
                    reader.GetInt32(5));
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogUnitOutcome> RecordCachedBlobAsync(
        string blobId,
        string storageKey,
        string localPath,
        long sizeBytes,
        CancellationToken cancellationToken)
    {
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    INSERT INTO local_cache (blob_id, storage_key, local_path, size_bytes, last_accessed_ms, pin_count)
                    VALUES (@blobId, @storageKey, @localPath, @sizeBytes, @nowMs, 0)
                    ON CONFLICT(blob_id) DO UPDATE SET
                        storage_key = excluded.storage_key,
                        local_path = excluded.local_path,
                        size_bytes = excluded.size_bytes,
                        last_accessed_ms = MAX(last_accessed_ms, excluded.last_accessed_ms);
                    """;
                cmd.Parameters.AddWithValue("@blobId", blobId);
                cmd.Parameters.AddWithValue("@storageKey", storageKey);
                cmd.Parameters.AddWithValue("@localPath", localPath);
                cmd.Parameters.AddWithValue("@sizeBytes", sizeBytes);
                cmd.Parameters.AddWithValue("@nowMs", nowMs);
                await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to record cached blob '{blobId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public void TouchCachedBlob(string blobId)
    {
        if (string.IsNullOrEmpty(blobId))
        {
            return;
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_touchLock)
        {
            if (!_pendingTouches.TryGetValue(blobId, out var existing) || nowMs > existing)
            {
                _pendingTouches[blobId] = nowMs;
            }
        }
    }

    public async ValueTask<CatalogUnitOutcome> FlushPendingTouchesAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, long> batch;
        lock (_touchLock)
        {
            if (_pendingTouches.Count == 0)
            {
                return true;
            }

            batch = _pendingTouches;
            _pendingTouches = new Dictionary<string, long>(StringComparer.Ordinal);
        }

        CatalogUnitOutcome outcome;
        try
        {
            outcome = await _db.WriteAsync<CatalogUnitOutcome>(
                async (conn, tx, ct) =>
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        """
                        UPDATE local_cache
                        SET last_accessed_ms = MAX(last_accessed_ms, @ts)
                        WHERE blob_id = @blobId;
                        """;
                    var tsParam = cmd.Parameters.Add(new SqliteParameter("@ts", 0L));
                    var idParam = cmd.Parameters.Add(new SqliteParameter("@blobId", string.Empty));
                    foreach (var (blobId, timestampMs) in batch)
                    {
                        tsParam.Value = timestampMs;
                        idParam.Value = blobId;
                        await cmd.ExecuteNonQueryAsync(ct);
                    }

                    await tx.CommitAsync(ct);
                    return true;
                },
                ex => new FileCatalogStorageError($"Failed to flush cache access timestamps: {ex.Message}"),
                msg => new FileCatalogStorageError(msg),
                cancellationToken);
        }
        catch
        {
            RestorePendingTouches(batch);
            throw;
        }

        var failed = outcome switch
        {
            bool => false,
            FileCatalogStorageError => true,
        };
        if (failed)
        {
            RestorePendingTouches(batch);
        }

        return outcome;
    }

    public ValueTask<CatalogCacheListOutcome> ListEvictionCandidatesAsync(
        DateTimeOffset olderThanUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        var cutoffMs = olderThanUtc.ToUnixTimeMilliseconds();
        var effectiveLimit = Math.Clamp(limit, 1, MaxEvictionBatchLimit);
        return _db.ReadAsync<CatalogCacheListOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT blob_id, storage_key, local_path, size_bytes, last_accessed_ms, pin_count
                    FROM local_cache
                    WHERE pin_count = 0 AND last_accessed_ms < @cutoffMs
                    ORDER BY last_accessed_ms ASC
                    LIMIT @limit;
                    """;
                cmd.Parameters.AddWithValue("@cutoffMs", cutoffMs);
                cmd.Parameters.AddWithValue("@limit", effectiveLimit);
                var items = new List<LocalCacheRecord>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var blobId = reader.GetString(0);
                    var lastAccessedMs = reader.GetInt64(4);
                    lock (_touchLock)
                    {
                        if (_pendingTouches.TryGetValue(blobId, out var pendingMs) && pendingMs >= cutoffMs)
                        {
                            continue;
                        }
                    }

                    items.Add(new LocalCacheRecord(
                        blobId,
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt64(3),
                        DateTimeOffset.FromUnixTimeMilliseconds(lastAccessedMs),
                        reader.GetInt32(5)));
                }

                return items;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> RemoveCachedBlobAsync(
        string blobId,
        CancellationToken cancellationToken)
    {
        lock (_touchLock)
        {
            _pendingTouches.Remove(blobId);
        }

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM local_cache WHERE blob_id = @blobId;";
                cmd.Parameters.AddWithValue("@blobId", blobId);
                await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to remove cached blob '{blobId}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<long> GetTotalCachedBytesAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(SUM(size_bytes), 0) FROM local_cache;";
                var scalar = await cmd.ExecuteScalarAsync(ct);
                return scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            },
            msg =>
            {
                LogCatalogReadWarning(_logger, nameof(GetTotalCachedBytesAsync), msg);
                return 0L;
            },
            cancellationToken);

    private void RestorePendingTouches(Dictionary<string, long> failedBatch)
    {
        lock (_touchLock)
        {
            foreach (var (blobId, timestampMs) in failedBatch)
            {
                if (!_pendingTouches.TryGetValue(blobId, out var current) || timestampMs > current)
                {
                    _pendingTouches[blobId] = timestampMs;
                }
            }
        }
    }
}
