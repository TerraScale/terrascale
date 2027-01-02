using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public readonly record struct CatalogUploadTarget(FileBucketRecord Bucket, ObjectInfo? ExistingObject);

public readonly union CatalogUploadTargetOutcome(
    CatalogUploadTarget,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly record struct FileCatalogDedupeMiss;

public readonly union CatalogDedupeCommitOutcome(
    CommitObjectResult,
    FileCatalogDedupeMiss,
    FileCatalogConflict,
    FileCatalogPreconditionFailed,
    FileCatalogNotFound,
    FileCatalogStorageError);

public sealed partial class FileCatalogStore
{
    private readonly record struct ReusableBlob(string BlobId, string StorageKey, uint? Crc32C);
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _payloadBuffer;

    private const int MaxPooledPayloadBufferCapacity = 65_536;

    private const string SelectObjectColumns = """
        SELECT o.id, o.bucket_id, b.project_id, b.name, o.object_key, o.version_id, o.blob_id, bl.storage_key,
               o.content_type, o.size_bytes, o.sha256, o.etag, o.custom_meta, o.created_at_ms, o.updated_at_ms
        """;

    internal async ValueTask<CatalogObjectCommitOutcome> CommitObjectAsync(
        CommitObjectInput input,
        bool isFreshBlob,
        CancellationToken cancellationToken,
        bool deduplicateBlob = false)
    {
        var outcome = await CommitObjectCoreAsync(input, isFreshBlob, deduplicateBlob, requireExistingBlob: false, cancellationToken);
        return outcome switch
        {
            CommitObjectResult res => res,
            FileCatalogDedupeMiss => new FileCatalogStorageError("Unexpected deduplication miss during commit."),
            FileCatalogConflict conflict => conflict,
            FileCatalogPreconditionFailed failed => failed,
            FileCatalogNotFound nf => nf,
            FileCatalogStorageError err => err,
        };
    }

    internal ValueTask<CatalogDedupeCommitOutcome> CommitDeduplicatedObjectAsync(
        CommitObjectInput input,
        CancellationToken cancellationToken) =>
        CommitObjectCoreAsync(input, isFreshBlob: false, deduplicateBlob: true, requireExistingBlob: true, cancellationToken);

    private ValueTask<CatalogDedupeCommitOutcome> CommitObjectCoreAsync(
        CommitObjectInput input,
        bool isFreshBlob,
        bool deduplicateBlob,
        bool requireExistingBlob,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (LocalWriteRefusal is { } refused)
        {
            return ValueTask.FromResult<CatalogDedupeCommitOutcome>(refused);
        }

        if (requireExistingBlob && !CanDeduplicateBlobs)
        {
            return ValueTask.FromResult<CatalogDedupeCommitOutcome>(new FileCatalogDedupeMiss());
        }

        var now = _timeProvider.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var sha256Bytes = input.Sha256Bytes.Length > 0
            ? input.Sha256Bytes
            : Convert.FromHexString(input.Sha256Hex);
        var sha256Hex = input.Sha256Hex.Length > 0
            ? NormalizeHexLower(input.Sha256Hex)
            : Convert.ToHexStringLower(sha256Bytes);
        var customMetaBytes = input.CustomMetaJson is null ? null : Encoding.UTF8.GetBytes(input.CustomMetaJson);
        var blobState = input.StoredRemotely ? BlobStateRemote : BlobStateLocal;
        var versionId = Ulid.NewUlid(now).ToString();

        return _db.WriteAsync<CatalogDedupeCommitOutcome>(
            async (conn, tx, ct) =>
            {
                ClearPendingCacheFileDeletes();
                try
                {
                    var hlc = _clock.Next();
                    string? resolvedProjectId = null;
                    string? resolvedBucketName = null;
                    long genHlc = 0;
                    var genOrigin = string.Empty;
                    CachedBucketState? cachedBucket = null;
                    if (!input.Conditions.HasConditions
                        && _bucketKeyById.TryGetValue(input.BucketId, out var cachedBucketKey)
                        && _bucketsByName.TryGetValue(cachedBucketKey, out var hitBucket))
                    {
                        cachedBucket = hitBucket;
                        resolvedProjectId = cachedBucketKey.ProjectId;
                        resolvedBucketName = cachedBucketKey.BucketName;
                        genHlc = hitBucket.GenHlc;
                        genOrigin = hitBucket.GenOrigin;
                    }
                    else
                    {
                        await using var bucketCmd = conn.CreateCommand();
                        bucketCmd.Transaction = tx;
                        bucketCmd.CommandText = $"SELECT b.project_id, b.name, b.hlc, b.origin_node FROM buckets b WHERE b.id = @bucketId AND NOT {BucketCoveredSql} LIMIT 1;";
                        bucketCmd.Parameters.AddWithValue("@bucketId", input.BucketId);
                        await using var reader = await bucketCmd.ExecuteReaderAsync(ct);
                        if (await reader.ReadAsync(ct))
                        {
                            resolvedProjectId = reader.GetString(0);
                            resolvedBucketName = reader.GetString(1);
                            genHlc = reader.GetInt64(2);
                            genOrigin = reader.GetString(3);
                        }
                    }

                    if (resolvedProjectId is null || resolvedBucketName is null)
                    {
                        await tx.RollbackAsync(ct);
                        return new FileCatalogNotFound($"Bucket '{input.BucketId}' not found.");
                    }

                    var needsTombstoneDelete = !_tombstonesTracked || _tombstones.Contains((input.BucketId, input.Key));
                    if (_hasBucketTombstones || needsTombstoneDelete || cachedBucket is not { ObjectsComplete: true })
                    {
                        await PurgeCoveredObjectLockedAsync(conn, tx, input.BucketId, input.Key, nowMs, ct);
                    }
                    string? existingId = null;
                    string? existingBlobId = null;
                    string? existingStorageKey = null;
                    long existingCreatedAtMs = nowMs;
                    long existingSizeBytes = 0;
                    string? existingSha256 = null;
                    DateTimeOffset existingUpdatedAt = default;
                    if (input.MinimumReplacedBytes == 0 && cachedBucket is { ObjectsComplete: true })
                    {
                        if (_objectsByBucketId.TryGetValue((input.BucketId, input.Key), out var cachedExisting))
                        {
                            existingId = cachedExisting.Id;
                            existingBlobId = cachedExisting.BlobId;
                            existingStorageKey = cachedExisting.StorageKey;
                            existingCreatedAtMs = cachedExisting.CreatedAt.ToUnixTimeMilliseconds();
                            existingSizeBytes = cachedExisting.SizeBytes;
                        }
                    }
                    else
                    {
                        await using var existingCmd = conn.CreateCommand();
                        existingCmd.Transaction = tx;
                        existingCmd.CommandText =
                            """
                            SELECT o.id, o.blob_id, bl.storage_key, o.created_at_ms, o.size_bytes, o.sha256, o.updated_at_ms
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
                            existingSizeBytes = reader.GetInt64(4);
                            if (input.Conditions.HasConditions)
                            {
                                existingSha256 = Convert.ToHexStringLower((byte[])reader.GetValue(5));
                                existingUpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6));
                            }
                        }
                    }

                    if (input.Conditions.HasConditions
                        && ObjectHttp.FailsWritePrecondition(input.Conditions, existingSha256, existingUpdatedAt))
                    {
                        await tx.RollbackAsync(ct);
                        return new FileCatalogPreconditionFailed($"Precondition failed for object '{input.Key}'.");
                    }

                    if (existingSizeBytes < input.MinimumReplacedBytes)
                    {
                        await tx.RollbackAsync(ct);
                        return new FileCatalogConflict("The object changed during upload. Retry the upload to recalculate available storage.");
                    }

                    var effectiveBlobId = input.BlobId;
                    var effectiveStorageKey = input.StorageKey;
                    var effectiveCrc32C = input.Crc32C;
                    var useFreshBlobPath = isFreshBlob;
                    if (requireExistingBlob || (deduplicateBlob && isFreshBlob && CanDeduplicateBlobs))
                    {
                        var reusable = await FindReusableBlobLockedAsync(
                            conn,
                            tx,
                            resolvedProjectId,
                            sha256Bytes,
                            input.SizeBytes,
                            blobState,
                            ct);
                        if (reusable is { } found)
                        {
                            effectiveBlobId = found.BlobId;
                            effectiveStorageKey = found.StorageKey;
                            effectiveCrc32C = found.Crc32C ?? input.Crc32C;
                            useFreshBlobPath = false;
                        }
                        else if (requireExistingBlob)
                        {
                            await tx.RollbackAsync(ct);
                            return new FileCatalogDedupeMiss();
                        }
                    }

                    var objectId = existingId ?? Ulid.NewUlid(now).ToString();
                    var createdAtMs = existingId is not null ? existingCreatedAtMs : nowMs;
                    var sameBlob = existingBlobId is not null && string.Equals(existingBlobId, effectiveBlobId, StringComparison.Ordinal);
                    var payloadJson = SerializeObjectPutPayload(
                        objectId,
                        versionId,
                        input.ContentType,
                        input.SizeBytes,
                        sha256Hex,
                        input.ETag,
                        effectiveCrc32C,
                        input.StoredRemotely,
                        input.CustomMetaJson,
                        createdAtMs,
                        nowMs,
                        resolvedBucketName,
                        genHlc,
                        genOrigin,
                        input.StoredRemotely && _storageScope.Length > 0 ? _storageScope : null);

                    string? replacedBlobId = null;
                    string? replacedStorageKey = null;
                    long opSeq;

                    if (useFreshBlobPath && existingId is null && !needsTombstoneDelete)
                    {
                        opSeq = _db.ExecuteFastObjectCommit(
                            conn,
                            effectiveBlobId,
                            resolvedProjectId,
                            effectiveStorageKey,
                            sha256Bytes,
                            effectiveCrc32C,
                            input.SizeBytes,
                            blobState,
                            nowMs,
                            input.BucketId,
                            input.Key,
                            objectId,
                            versionId,
                            input.ContentType,
                            input.ETag,
                            customMetaBytes,
                            createdAtMs,
                            hlc,
                            _nodeId,
                            genHlc,
                            genOrigin,
                            (int)FileOpKind.ObjectPut,
                            payloadJson,
                            CurrentCatalogFormat);
                        tx.Commit();
                    }
                    else
                    {
                        _ = await UpsertBlobLockedAsync(
                            conn,
                            tx,
                            new BlobRow(effectiveBlobId, resolvedProjectId, effectiveStorageKey, sha256Bytes, effectiveCrc32C, input.SizeBytes, blobState, nowMs),
                            sameBlob ? 0 : 1,
                            ct);
                        await UpsertObjectLockedAsync(
                            conn,
                            tx,
                            new ObjectRow(
                                input.BucketId,
                                input.Key,
                                objectId,
                                versionId,
                                effectiveBlobId,
                                input.ContentType,
                                input.SizeBytes,
                                sha256Bytes,
                                input.ETag,
                                input.CustomMetaJson,
                                createdAtMs,
                                nowMs,
                                hlc,
                                _nodeId,
                                genHlc,
                                genOrigin),
                            ct);
                        if (needsTombstoneDelete)
                        {
                            await DeleteObjectTombstoneLockedAsync(conn, tx, input.BucketId, input.Key, ct);
                        }

                        if (existingBlobId is not null && !sameBlob)
                        {
                            replacedBlobId = existingBlobId;
                            replacedStorageKey = existingStorageKey;
                            _ = await DecrementBlobAndQueueDeleteAsync(conn, tx, existingBlobId, 1, nowMs, ct);
                        }

                        opSeq = await AppendOpLogAsync(
                            conn,
                            tx,
                            hlc,
                            _nodeId,
                            FileOpKind.ObjectPut,
                            resolvedProjectId,
                            input.BucketId,
                            input.Key,
                            effectiveBlobId,
                            effectiveStorageKey,
                            payloadJson,
                            ct);
                        await tx.CommitAsync(ct);
                    }

                    DeletePendingCacheFiles(TakePendingCacheFileDeletes());
                    var record = new FileObjectRecord(
                        objectId,
                        input.BucketId,
                        resolvedProjectId,
                        resolvedBucketName,
                        input.Key,
                        versionId,
                        effectiveBlobId,
                        effectiveStorageKey,
                        input.ContentType,
                        input.SizeBytes,
                        sha256Hex,
                        input.ETag,
                        input.CustomMetaJson,
                        DateTimeOffset.FromUnixTimeMilliseconds(createdAtMs),
                        DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
                    OnObjectCommittedLocked(record, existingId is not null, existingSizeBytes);
                    if (_tombstonesTracked && needsTombstoneDelete)
                    {
                        _tombstones.Remove((input.BucketId, input.Key));
                    }

                    NotifyLocalCommit(opSeq, hlc);
                    return new CommitObjectResult(record, replacedBlobId, replacedStorageKey);
                }
                finally
                {
                    ClearPendingCacheFileDeletes();
                }
            },
            ex => FileCatalogDb.IsForeignKeyViolation(ex)
                ? new FileCatalogNotFound($"Bucket '{input.BucketId}' not found.")
                : new FileCatalogStorageError($"Failed to commit object '{input.Key}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static async ValueTask<ReusableBlob?> FindReusableBlobLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string projectId,
        byte[] sha256Bytes,
        long sizeBytes,
        int expectedState,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            SELECT b.blob_id, b.storage_key, b.crc32c
            FROM blobs b
            WHERE b.project_id = @projectId
              AND b.sha256 = @sha256
              AND b.size_bytes = @sizeBytes
              AND b.state = @expectedState
              AND b.ref_count > 0
              AND NOT EXISTS (
                  SELECT 1 FROM storage_jobs j
                  WHERE j.kind = 1 AND (j.payload = b.blob_id OR j.target_key = b.storage_key))
              AND NOT EXISTS (
                  SELECT 1 FROM storage_jobs j
                  WHERE j.kind = 3 AND j.payload = b.blob_id)
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@sha256", sha256Bytes);
        cmd.Parameters.AddWithValue("@sizeBytes", sizeBytes);
        cmd.Parameters.AddWithValue("@expectedState", expectedState);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var crc = reader.IsDBNull(2) ? (uint?)null : (uint)reader.GetInt64(2);
        return new ReusableBlob(reader.GetString(0), reader.GetString(1), crc);
    }

    public ValueTask<CatalogUploadTargetOutcome> GetBucketAndObjectAsync(
        string projectId,
        string bucketName,
        string key,
        CancellationToken cancellationToken)
    {
        if (_bucketsByName.TryGetValue((projectId, bucketName), out var bucketState))
        {
            if (_objectsByName.TryGetValue(new ObjectNameKey(projectId, bucketName, key), out var cachedObj))
            {
                return ValueTask.FromResult<CatalogUploadTargetOutcome>(new CatalogUploadTarget(bucketState.Identity, cachedObj.ToObjectInfo()));
            }

            if (bucketState.ObjectsComplete)
            {
                return ValueTask.FromResult<CatalogUploadTargetOutcome>(new CatalogUploadTarget(bucketState.Identity, null));
            }
        }

        var epoch = Interlocked.Read(ref _catalogCacheEpoch);
        return _db.ReadAsync<CatalogUploadTargetOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    SELECT b.id, b.project_id, b.name, b.object_count, b.total_bytes, b.created_at_ms,
                           o.id, o.size_bytes, o.content_type, o.sha256, o.updated_at_ms,
                           b.hlc, b.origin_node
                    FROM buckets b
                    LEFT JOIN objects o ON o.bucket_id = b.id AND o.object_key = @key AND NOT {ObjectCoveredSql}
                    WHERE b.project_id = @projectId AND b.name = @bucketName AND NOT {BucketCoveredSql}
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.Parameters.AddWithValue("@bucketName", bucketName);
                cmd.Parameters.AddWithValue("@key", key);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    return new FileCatalogNotFound($"Bucket '{LogicalBucketName(bucketName)}' not found.");
                }

                var bucket = new FileBucketRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)));
                ObjectInfo? existingObject = reader.IsDBNull(6)
                    ? null
                    : new ObjectInfo(
                        reader.GetString(6),
                        BucketIdFor(projectId, bucketName),
                        key,
                        reader.GetString(8),
                        reader.GetInt64(7),
                        Convert.ToHexStringLower((byte[])reader.GetValue(9)),
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)));
                var genHlc = reader.GetInt64(11);
                var genOrigin = reader.GetString(12);
                CacheBucketOnRead(bucket, bucket.ObjectCount == 0, genHlc, genOrigin, epoch);
                return new CatalogUploadTarget(bucket, existingObject);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogObjectLookupOutcome> GetObjectByNameAsync(
        string projectId,
        string bucketName,
        string key,
        CancellationToken cancellationToken)
    {
        if (_objectsByName.TryGetValue(new ObjectNameKey(projectId, bucketName, key), out var cached))
        {
            return ValueTask.FromResult<CatalogObjectLookupOutcome>(cached);
        }

        if (_bucketsByName.TryGetValue((projectId, bucketName), out var bucketState)
            && bucketState.ObjectsComplete)
        {
            return ValueTask.FromResult<CatalogObjectLookupOutcome>(new FileCatalogNotFound($"Object '{key}' not found."));
        }

        var epoch = Interlocked.Read(ref _catalogCacheEpoch);
        return _db.ReadAsync<CatalogObjectLookupOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    {SelectObjectColumns}
                    FROM buckets b
                    JOIN objects o ON o.bucket_id = b.id
                    JOIN blobs bl ON bl.blob_id = o.blob_id
                    WHERE b.project_id = @projectId AND b.name = @bucketName AND o.object_key = @key AND NOT {ObjectCoveredSql}
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.Parameters.AddWithValue("@bucketName", bucketName);
                cmd.Parameters.AddWithValue("@key", key);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    return new FileCatalogNotFound($"Object '{key}' not found.");
                }

                var obj = ReadObject(reader);
                CacheObjectOnRead(obj, epoch);
                return obj;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public async ValueTask<CatalogObjectDeleteOutcome> DeleteObjectAsync(
        string bucketId,
        string key,
        ObjectWriteConditions conditions,
        CancellationToken cancellationToken)
    {
        if (LocalWriteRefusal is { } refused)
        {
            return refused;
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        string? objectId = null;
        var outcome = await _db.WriteAsync<CatalogObjectDeleteOutcome>(
            async (conn, tx, ct) =>
            {
                var hlc = _clock.Next();
                string? blobId = null;
                string? storageKey = null;
                long sizeBytes = 0;
                string? projectId = null;
                string? bucketName = null;
                var preconditionFailed = false;
                await using (var findCmd = conn.CreateCommand())
                {
                    findCmd.Transaction = tx;
                    findCmd.CommandText =
                        $"""
                        SELECT o.blob_id, bl.storage_key, o.size_bytes, b.project_id, o.id, b.name, o.sha256, o.updated_at_ms
                        FROM objects o
                        JOIN blobs bl ON bl.blob_id = o.blob_id
                        JOIN buckets b ON b.id = o.bucket_id
                        WHERE o.bucket_id = @bucketId AND o.object_key = @key AND NOT {ObjectCoveredSql}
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
                        objectId = reader.GetString(4);
                        bucketName = reader.GetString(5);
                        if (conditions.HasConditions)
                        {
                            var sha256 = Convert.ToHexStringLower((byte[])reader.GetValue(6));
                            var updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7));
                            preconditionFailed = ObjectHttp.FailsWritePrecondition(conditions, sha256, updatedAt);
                        }
                    }
                }

                if (preconditionFailed)
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogPreconditionFailed($"Precondition failed for object '{key}'.");
                }

                if (blobId is null || storageKey is null || projectId is null || bucketName is null)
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

                await UpsertObjectTombstoneLockedAsync(conn, tx, bucketId, projectId, key, hlc, _nodeId, nowMs, ct);
                _ = await DecrementBlobAndQueueDeleteAsync(conn, tx, blobId, 1, nowMs, ct);
                var seq = await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.ObjectDelete, projectId, bucketId, key, blobId, storageKey, SerializeBucketNamePayload(bucketName), ct);
                await tx.CommitAsync(ct);
                OnObjectDeletedLocked(projectId, bucketId, bucketName, key, sizeBytes);
                NotifyLocalCommit(seq, hlc);
                return new DeletedObjectResult(key, blobId, storageKey, sizeBytes);
            },
            ex => new FileCatalogStorageError($"Failed to delete object '{key}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        var retired = outcome switch
        {
            DeletedObjectResult => objectId,
            FileCatalogPreconditionFailed => null,
            FileCatalogNotFound => null,
            FileCatalogStorageError => null,
        };
        if (retired is not null)
        {
            await RetireLegacyDocumentAfterDeleteAsync(LegacyObjectsCollection, retired, cancellationToken);
        }

        return outcome;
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

    private static string NormalizeHexLower(string hex)
    {
        for (var i = 0; i < hex.Length; i++)
        {
            if ((uint)(hex[i] - 'A') <= 'Z' - 'A')
            {
                return hex.ToLowerInvariant();
            }
        }

        return hex;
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
        long updatedAtMs,
        string bucketName,
        long genHlc,
        string genOrigin,
        string? storageScope = null)
    {
        var buffer = _payloadBuffer;
        if (buffer is null)
        {
            buffer = new ArrayBufferWriter<byte>(512);
            _payloadBuffer = buffer;
        }
        else
        {
            buffer.ResetWrittenCount();
        }

        try
        {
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
            if (storedRemotely && storageScope is { Length: > 0 })
            {
                writer.WriteString("storageScope", storageScope);
            }

            if (customMetaJson is not null)
            {
                writer.WriteString("customMetaJson", customMetaJson);
            }

            writer.WriteNumber("createdAtMs", createdAtMs);
            writer.WriteNumber("updatedAtMs", updatedAtMs);
            writer.WriteString("bucketName", bucketName);
            writer.WriteNumber("genHlc", genHlc);
            writer.WriteString("genOrigin", genOrigin);
            writer.WriteEndObject();
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            if (buffer.Capacity > MaxPooledPayloadBufferCapacity)
            {
                _payloadBuffer = null;
            }
        }
    }
}
