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

    private void StoreProjectStatsOnRead(ProjectFileStats stats, long epoch)
    {
        if (Volatile.Read(ref _projectStatsEpoch) != epoch)
        {
            return;
        }

        if (_projectStatsCache.Count >= MaxCachedProjectStats && !_projectStatsCache.ContainsKey(stats.ProjectId))
        {
            _projectStatsCache.Clear();
        }

        _projectStatsCache[stats.ProjectId] = stats;
        Thread.MemoryBarrier();
        if (Volatile.Read(ref _projectStatsEpoch) != epoch)
        {
            _projectStatsCache.TryRemove(stats.ProjectId, out _);
        }
    }

    private void CacheBucketOnRead(FileBucketRecord bucket, bool objectsComplete, long genHlc, string genOrigin, long epoch)
    {
        if (Volatile.Read(ref _catalogCacheEpoch) != epoch)
        {
            return;
        }

        var nameKey = (bucket.ProjectId, bucket.Name);
        if (_bucketsByName.Count >= MaxCachedBuckets && !_bucketsByName.ContainsKey(nameKey))
        {
            ClearMetadataCachesOnly();
            return;
        }

        _bucketsByName.TryAdd(nameKey, new CachedBucketState(bucket, objectsComplete, genHlc, genOrigin));
        _bucketKeyById[bucket.Id] = nameKey;
        Thread.MemoryBarrier();
        if (Volatile.Read(ref _catalogCacheEpoch) != epoch)
        {
            _bucketsByName.TryRemove(nameKey, out _);
            _bucketKeyById.TryRemove(bucket.Id, out _);
        }
    }

    private void CacheObjectOnRead(FileObjectRecord obj, long epoch)
    {
        if (Volatile.Read(ref _catalogCacheEpoch) != epoch)
        {
            return;
        }

        var nameKey = new ObjectNameKey(obj.ProjectId, obj.BucketName, obj.Key);
        if (_objectsByName.TryAdd(nameKey, obj))
        {
            if (Interlocked.Increment(ref _cachedObjectCount) > MaxCachedObjects)
            {
                EvictObjectCache();
                return;
            }
        }
        else
        {
            _objectsByName[nameKey] = obj;
        }

        _objectsByBucketId[(obj.BucketId, obj.Key)] = obj;
        Thread.MemoryBarrier();
        if (Volatile.Read(ref _catalogCacheEpoch) != epoch)
        {
            if (_objectsByName.TryRemove(nameKey, out _))
            {
                Interlocked.Decrement(ref _cachedObjectCount);
            }

            _objectsByBucketId.TryRemove((obj.BucketId, obj.Key), out _);
        }
    }

    private void OnBucketCreatedLocked(FileBucketRecord bucket, long genHlc, string genOrigin)
    {
        Interlocked.Increment(ref _projectStatsEpoch);
        Interlocked.Increment(ref _catalogCacheEpoch);
        if (!IsManagedBucket(bucket.Name) && _projectStatsCache.TryGetValue(bucket.ProjectId, out var stats))
        {
            _projectStatsCache[bucket.ProjectId] = stats with { BucketCount = stats.BucketCount + 1 };
        }

        var nameKey = (bucket.ProjectId, bucket.Name);
        if (_bucketsByName.Count >= MaxCachedBuckets && !_bucketsByName.ContainsKey(nameKey))
        {
            ClearMetadataCachesOnly();
        }

        _bucketsByName[nameKey] = new CachedBucketState(bucket, ObjectsComplete: true, genHlc, genOrigin);
        _bucketKeyById[bucket.Id] = nameKey;
    }

    private void OnObjectCommittedLocked(FileObjectRecord record, bool wasExisting, long previousSizeBytes)
    {
        Interlocked.Increment(ref _projectStatsEpoch);
        Interlocked.Increment(ref _catalogCacheEpoch);
        if (_projectStatsCache.TryGetValue(record.ProjectId, out var stats))
        {
            var delta = record.SizeBytes - (wasExisting ? previousSizeBytes : 0L);
            var managedBucket = IsManagedBucket(record.BucketName);
            _projectStatsCache[record.ProjectId] = stats with
            {
                ObjectCount = wasExisting || managedBucket ? stats.ObjectCount : stats.ObjectCount + 1,
                TotalBytes = Math.Max(0L, stats.TotalBytes + delta),
                FunctionCodeBytes = IsInternalBucket(record.BucketName) ? Math.Max(0L, stats.FunctionCodeBytes + delta) : stats.FunctionCodeBytes,
                AppStorageBytes = record.BucketName == HostedAppsBucketName ? Math.Max(0L, stats.AppStorageBytes + delta) : stats.AppStorageBytes,
            };
        }

        var nameKey = new ObjectNameKey(record.ProjectId, record.BucketName, record.Key);
        if (_objectsByName.TryAdd(nameKey, record))
        {
            if (Interlocked.Increment(ref _cachedObjectCount) > MaxCachedObjects)
            {
                EvictObjectCache();
                if (_objectsByName.TryAdd(nameKey, record))
                {
                    Interlocked.Increment(ref _cachedObjectCount);
                }
            }
        }
        else
        {
            _objectsByName[nameKey] = record;
        }

        _objectsByBucketId[(record.BucketId, record.Key)] = record;
    }

    private void OnObjectDeletedLocked(string projectId, string bucketId, string bucketName, string key, long sizeBytes)
    {
        Interlocked.Increment(ref _projectStatsEpoch);
        Interlocked.Increment(ref _catalogCacheEpoch);
        if (_projectStatsCache.TryGetValue(projectId, out var stats))
        {
            var managedBucket = IsManagedBucket(bucketName);
            _projectStatsCache[projectId] = stats with
            {
                ObjectCount = managedBucket ? stats.ObjectCount : Math.Max(0L, stats.ObjectCount - 1),
                TotalBytes = Math.Max(0L, stats.TotalBytes - sizeBytes),
                FunctionCodeBytes = IsInternalBucket(bucketName) ? Math.Max(0L, stats.FunctionCodeBytes - sizeBytes) : stats.FunctionCodeBytes,
                AppStorageBytes = bucketName == HostedAppsBucketName ? Math.Max(0L, stats.AppStorageBytes - sizeBytes) : stats.AppStorageBytes,
            };
        }

        if (_objectsByName.TryRemove(new ObjectNameKey(projectId, bucketName, key), out _))
        {
            Interlocked.Decrement(ref _cachedObjectCount);
        }

        _objectsByBucketId.TryRemove((bucketId, key), out _);
        TrackTombstoneLocked(bucketId, key);
    }

    private void OnBucketDeletedLocked(string projectId, string bucketId, string bucketName)
    {
        Interlocked.Increment(ref _projectStatsEpoch);
        Interlocked.Increment(ref _catalogCacheEpoch);
        _projectStatsCache.TryRemove(projectId, out _);
        _bucketsByName.TryRemove((projectId, bucketName), out _);
        _bucketKeyById.TryRemove(bucketId, out _);
        foreach (var pair in _objectsByBucketId)
        {
            if (string.Equals(pair.Key.BucketId, bucketId, StringComparison.Ordinal))
            {
                _objectsByBucketId.TryRemove(pair.Key, out _);
                if (_objectsByName.TryRemove(new ObjectNameKey(pair.Value.ProjectId, pair.Value.BucketName, pair.Value.Key), out _))
                {
                    Interlocked.Decrement(ref _cachedObjectCount);
                }
            }
        }

        if (_tombstonesTracked && _tombstones.Count > 0)
        {
            _tombstones.RemoveWhere(item => string.Equals(item.BucketId, bucketId, StringComparison.Ordinal));
        }

        _hasBucketTombstones = true;
    }

    private void InvalidateProjectCachesLocked(string projectId)
    {
        Interlocked.Increment(ref _projectStatsEpoch);
        Interlocked.Increment(ref _catalogCacheEpoch);
        _projectStatsCache.TryRemove(projectId, out _);
        foreach (var pair in _bucketsByName)
        {
            if (string.Equals(pair.Key.ProjectId, projectId, StringComparison.Ordinal)
                && _bucketsByName.TryRemove(pair.Key, out var removed))
            {
                _bucketKeyById.TryRemove(removed.Identity.Id, out _);
            }
        }

        foreach (var pair in _objectsByName)
        {
            if (string.Equals(pair.Key.ProjectId, projectId, StringComparison.Ordinal)
                && _objectsByName.TryRemove(pair.Key, out var removed))
            {
                Interlocked.Decrement(ref _cachedObjectCount);
                _objectsByBucketId.TryRemove((removed.BucketId, removed.Key), out _);
            }
        }

        _tombstonesTracked = false;
        _hasBucketTombstones = true;
        _tombstones.Clear();
    }

    private void ClearCatalogCachesLocked()
    {
        Interlocked.Increment(ref _projectStatsEpoch);
        _projectStatsCache.Clear();
        ClearMetadataCachesOnly();
        _tombstonesTracked = false;
        _hasBucketTombstones = true;
        _tombstones.Clear();
    }

    private void ClearMetadataCachesOnly()
    {
        Interlocked.Increment(ref _catalogCacheEpoch);
        _bucketsByName.Clear();
        _bucketKeyById.Clear();
        _objectsByName.Clear();
        _objectsByBucketId.Clear();
        Volatile.Write(ref _cachedObjectCount, 0);
    }

    private void EvictObjectCache()
    {
        Interlocked.Increment(ref _catalogCacheEpoch);
        foreach (var pair in _bucketsByName)
        {
            if (pair.Value.ObjectsComplete)
            {
                _bucketsByName[pair.Key] = pair.Value with { ObjectsComplete = false };
            }
        }

        _objectsByName.Clear();
        _objectsByBucketId.Clear();
        Volatile.Write(ref _cachedObjectCount, 0);
    }

    private void TrackTombstoneLocked(string bucketId, string key)
    {
        if (!_tombstonesTracked)
        {
            return;
        }

        if (_tombstones.Count >= MaxTrackedTombstones)
        {
            _tombstonesTracked = false;
            _tombstones.Clear();
            return;
        }

        _tombstones.Add((bucketId, key));
    }
}
