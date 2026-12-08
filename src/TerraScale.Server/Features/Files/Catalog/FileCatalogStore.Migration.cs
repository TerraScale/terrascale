using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string LegacyMigrationMetaKey = "migrated_from_system_v1";
    private const int MigrationPageSize = 500;
    private const string LegacyBucketsCollection = "buckets";
    private const string LegacyObjectsCollection = "objects";
    private const string LegacyPendingS3PurgesCollection = "pending_s3_purges";
    private const string LegacyMirrorBlobKind = "mirror_blob";

    private sealed record PreparedLegacyObject(
        string LegacyBucketId,
        string ProjectId,
        string ObjectKey,
        string DocId,
        string BlobId,
        string StorageKey,
        string ContentType,
        long SizeBytes,
        byte[] Sha256Bytes,
        string Sha256Hex,
        uint? Crc32C,
        int BlobState,
        long CreatedAtMs,
        long UpdatedAtMs);

    public async ValueTask<CatalogUnitOutcome> MigrateFromSystemStoreAsync(CancellationToken cancellationToken)
    {
        var alreadyMigrated = await _db.ReadAsync(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM catalog_meta WHERE key = @key LIMIT 1;";
                cmd.Parameters.AddWithValue("@key", LegacyMigrationMetaKey);
                var scalar = await cmd.ExecuteScalarAsync(ct);
                return scalar is string value && string.Equals(value, "1", StringComparison.Ordinal);
            },
            static _ => false,
            cancellationToken);

        if (alreadyMigrated)
        {
            return true;
        }

        var (legacyBuckets, bucketReadError) = await ReadAllLegacyDocumentsAsync(LegacyBucketsCollection, cancellationToken);
        if (bucketReadError is not null)
        {
            return new FileCatalogStorageError(bucketReadError);
        }

        if (legacyBuckets.Count == 0)
        {
            var mirrorCleanupError = await CleanupLegacyMirrorTasksAsync(cancellationToken);
            if (mirrorCleanupError is not null)
            {
                return new FileCatalogStorageError(mirrorCleanupError);
            }

            return await MarkLegacyMigrationCompleteAsync(cancellationToken);
        }

        var (legacyObjects, objectReadError) = await ReadAllLegacyDocumentsAsync(LegacyObjectsCollection, cancellationToken);
        if (objectReadError is not null)
        {
            return new FileCatalogStorageError(objectReadError);
        }

        var bucketMap = new Dictionary<string, (string ProjectId, string Name, long CreatedAtMs)>(StringComparer.Ordinal);
        for (var i = 0; i < legacyBuckets.Count; i++)
        {
            var doc = legacyBuckets[i];
            var projectId = ReadOptionalString(doc, "project_id");
            var name = ReadOptionalString(doc, "name");
            if (projectId is not { Length: > 0 } || name is not { Length: > 0 })
            {
                continue;
            }

            bucketMap[doc.Id] = (projectId, name, doc.CreatedAt.ToUnixTimeMilliseconds());
        }

        var (preparedObjects, prepareError) = await PrepareLegacyObjectsAsync(bucketMap, legacyObjects, cancellationToken);
        if (prepareError is not null)
        {
            return new FileCatalogStorageError(prepareError);
        }

        var cleanupError = await CleanupLegacyMirrorTasksAsync(cancellationToken);
        if (cleanupError is not null)
        {
            return new FileCatalogStorageError(cleanupError);
        }

        var migratedBuckets = 0;
        var migratedObjects = 0;
        var commit = await _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                var canonicalBucketIds = new Dictionary<string, string>(bucketMap.Count, StringComparer.Ordinal);
                await using (var bucketCmd = conn.CreateCommand())
                await using (var resolveBucketCmd = conn.CreateCommand())
                {
                    bucketCmd.Transaction = tx;
                    bucketCmd.CommandText =
                        """
                        INSERT OR IGNORE INTO buckets (id, project_id, name, object_count, total_bytes, created_at_ms)
                        VALUES (@id, @projectId, @name, 0, 0, @createdAtMs);
                        """;
                    var pId = bucketCmd.Parameters.Add(new SqliteParameter("@id", string.Empty));
                    var pProject = bucketCmd.Parameters.Add(new SqliteParameter("@projectId", string.Empty));
                    var pName = bucketCmd.Parameters.Add(new SqliteParameter("@name", string.Empty));
                    var pCreated = bucketCmd.Parameters.Add(new SqliteParameter("@createdAtMs", 0L));

                    resolveBucketCmd.Transaction = tx;
                    resolveBucketCmd.CommandText =
                        """
                        SELECT id
                        FROM buckets
                        WHERE project_id = @projectId AND name = @name
                        LIMIT 1;
                        """;
                    var rProject = resolveBucketCmd.Parameters.Add(new SqliteParameter("@projectId", string.Empty));
                    var rName = resolveBucketCmd.Parameters.Add(new SqliteParameter("@name", string.Empty));

                    foreach (var (bucketId, info) in bucketMap)
                    {
                        pId.Value = bucketId;
                        pProject.Value = info.ProjectId;
                        pName.Value = info.Name;
                        pCreated.Value = info.CreatedAtMs;
                        var inserted = await bucketCmd.ExecuteNonQueryAsync(ct);
                        if (inserted > 0)
                        {
                            migratedBuckets += inserted;
                            canonicalBucketIds[bucketId] = bucketId;
                            continue;
                        }

                        rProject.Value = info.ProjectId;
                        rName.Value = info.Name;
                        var resolved = await resolveBucketCmd.ExecuteScalarAsync(ct);
                        if (resolved is not string canonicalId || canonicalId.Length == 0)
                        {
                            await tx.RollbackAsync(ct);
                            return new FileCatalogStorageError($"Failed to resolve canonical bucket id for '{info.ProjectId}/{info.Name}'.");
                        }

                        canonicalBucketIds[bucketId] = canonicalId;
                    }
                }

                await using (var checkObjCmd = conn.CreateCommand())
                await using (var blobCmd = conn.CreateCommand())
                await using (var objCmd = conn.CreateCommand())
                {
                    checkObjCmd.Transaction = tx;
                    checkObjCmd.CommandText = "SELECT 1 FROM objects WHERE bucket_id = @bucketId AND object_key = @objectKey LIMIT 1;";
                    var cBucketId = checkObjCmd.Parameters.Add(new SqliteParameter("@bucketId", string.Empty));
                    var cKey = checkObjCmd.Parameters.Add(new SqliteParameter("@objectKey", string.Empty));

                    blobCmd.Transaction = tx;
                    blobCmd.CommandText =
                        """
                        INSERT INTO blobs (blob_id, project_id, storage_key, sha256, crc32c, size_bytes, state, ref_count, created_at_ms)
                        VALUES (@blobId, @projectId, @storageKey, @sha256, @crc32c, @sizeBytes, @state, 1, @createdAtMs)
                        ON CONFLICT(blob_id) DO UPDATE SET
                            ref_count = ref_count + 1,
                            state = excluded.state;
                        """;
                    var bBlobId = blobCmd.Parameters.Add(new SqliteParameter("@blobId", string.Empty));
                    var bProjectId = blobCmd.Parameters.Add(new SqliteParameter("@projectId", string.Empty));
                    var bStorageKey = blobCmd.Parameters.Add(new SqliteParameter("@storageKey", string.Empty));
                    var bSha = blobCmd.Parameters.Add(new SqliteParameter("@sha256", Array.Empty<byte>()));
                    var bCrc = blobCmd.Parameters.Add(new SqliteParameter("@crc32c", DBNull.Value));
                    var bSize = blobCmd.Parameters.Add(new SqliteParameter("@sizeBytes", 0L));
                    var bState = blobCmd.Parameters.Add(new SqliteParameter("@state", BlobStateLocal));
                    var bCreated = blobCmd.Parameters.Add(new SqliteParameter("@createdAtMs", 0L));

                    objCmd.Transaction = tx;
                    objCmd.CommandText =
                        """
                        INSERT INTO objects (bucket_id, object_key, id, version_id, blob_id, content_type, size_bytes, sha256, etag, custom_meta, created_at_ms, updated_at_ms, hlc, origin_node)
                        VALUES (@bucketId, @objectKey, @id, @versionId, @blobId, @contentType, @sizeBytes, @sha256, @etag, NULL, @createdAtMs, @updatedAtMs, 0, '');
                        """;
                    var oBucketId = objCmd.Parameters.Add(new SqliteParameter("@bucketId", string.Empty));
                    var oKey = objCmd.Parameters.Add(new SqliteParameter("@objectKey", string.Empty));
                    var oId = objCmd.Parameters.Add(new SqliteParameter("@id", string.Empty));
                    var oVersion = objCmd.Parameters.Add(new SqliteParameter("@versionId", string.Empty));
                    var oBlobId = objCmd.Parameters.Add(new SqliteParameter("@blobId", string.Empty));
                    var oContentType = objCmd.Parameters.Add(new SqliteParameter("@contentType", string.Empty));
                    var oSize = objCmd.Parameters.Add(new SqliteParameter("@sizeBytes", 0L));
                    var oSha = objCmd.Parameters.Add(new SqliteParameter("@sha256", Array.Empty<byte>()));
                    var oEtag = objCmd.Parameters.Add(new SqliteParameter("@etag", string.Empty));
                    var oCreated = objCmd.Parameters.Add(new SqliteParameter("@createdAtMs", 0L));
                    var oUpdated = objCmd.Parameters.Add(new SqliteParameter("@updatedAtMs", 0L));

                    for (var i = 0; i < preparedObjects.Count; i++)
                    {
                        var item = preparedObjects[i];
                        if (!canonicalBucketIds.TryGetValue(item.LegacyBucketId, out var canonicalBucketId))
                        {
                            continue;
                        }

                        cBucketId.Value = canonicalBucketId;
                        cKey.Value = item.ObjectKey;
                        if (await checkObjCmd.ExecuteScalarAsync(ct) is not null and not DBNull)
                        {
                            continue;
                        }

                        bBlobId.Value = item.BlobId;
                        bProjectId.Value = item.ProjectId;
                        bStorageKey.Value = item.StorageKey;
                        bSha.Value = item.Sha256Bytes;
                        bCrc.Value = item.Crc32C is { } crc ? (long)crc : DBNull.Value;
                        bSize.Value = item.SizeBytes;
                        bState.Value = item.BlobState;
                        bCreated.Value = item.CreatedAtMs;
                        await blobCmd.ExecuteNonQueryAsync(ct);

                        oBucketId.Value = canonicalBucketId;
                        oKey.Value = item.ObjectKey;
                        oId.Value = item.DocId;
                        oVersion.Value = item.DocId;
                        oBlobId.Value = item.BlobId;
                        oContentType.Value = item.ContentType;
                        oSize.Value = item.SizeBytes;
                        oSha.Value = item.Sha256Bytes;
                        oEtag.Value = $"\"{item.Sha256Hex}\"";
                        oCreated.Value = item.CreatedAtMs;
                        oUpdated.Value = item.UpdatedAtMs;
                        migratedObjects += await objCmd.ExecuteNonQueryAsync(ct);
                    }
                }

                await WriteMetaLockedAsync(conn, tx, LegacyMigrationMetaKey, "1", ct);
                await tx.CommitAsync(ct);
                ClearCatalogCachesLocked();
                return true;
            },
            ex => new FileCatalogStorageError($"Legacy file catalog migration failed: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

        var ok = commit switch
        {
            bool => true,
            FileCatalogStorageError => false,
        };
        if (ok && (migratedBuckets > 0 || migratedObjects > 0))
        {
            LogLegacyMigrationCompleted(_logger, migratedBuckets, migratedObjects);
        }

        return commit;
    }

    private async ValueTask<(List<PreparedLegacyObject> Items, string? Error)> PrepareLegacyObjectsAsync(
        Dictionary<string, (string ProjectId, string Name, long CreatedAtMs)> bucketMap,
        List<StoredDocument> legacyObjects,
        CancellationToken cancellationToken)
    {
        var prepared = new List<PreparedLegacyObject>(legacyObjects.Count);
        if (legacyObjects.Count == 0)
        {
            return (prepared, null);
        }

        var filesRoot = Path.GetFullPath(Path.Combine(_serverConfig.DataDirectory, "files"));
        var filesRootPrefix = filesRoot.EndsWith(Path.DirectorySeparatorChar)
            ? filesRoot
            : filesRoot + Path.DirectorySeparatorChar;

        ObjectStoreClient? ownedLocalClient = null;
        ObjectStoreClient targetClient;
        if (_objectStore.IsEnabled)
        {
            targetClient = _objectStore;
        }
        else
        {
            var localConfig = StorageConfig.Disabled with
            {
                Mode = StorageBackendMode.LocalDisk,
                Bucket = "blobs",
                LocalDirectory = filesRoot,
            };
            ownedLocalClient = new ObjectStoreClient(localConfig, _timeProvider);
            targetClient = ownedLocalClient;
        }

        try
        {
            for (var i = 0; i < legacyObjects.Count; i++)
            {
                var doc = legacyObjects[i];
                var bucketId = ReadOptionalString(doc, "bucket_id");
                var rawObjectKey = ReadOptionalString(doc, "object_key");
                if (bucketId is null || rawObjectKey is not { Length: > 0 } || !bucketMap.TryGetValue(bucketId, out var bucketInfo))
                {
                    continue;
                }

                var candidateKey = rawObjectKey.Replace('\\', '/').TrimStart('/');
                var keyError = UnwrapObjectKeyError(ObjectKeys.Validate(candidateKey));
                if (keyError is not null)
                {
                    return ([], $"Legacy object '{doc.Id}' has invalid key '{rawObjectKey}': {keyError}");
                }

                var normalizedKey = candidateKey;
                var contentType = ReadOptionalString(doc, "content_type") ?? "application/octet-stream";
                var sizeBytes = Math.Max(0L, ReadOptionalLong(doc, "size_bytes"));
                var rawSha = ReadOptionalString(doc, "sha256") ?? string.Empty;
                var shaBytes = ParseSha256Bytes(rawSha);
                var shaHex = Convert.ToHexStringLower(shaBytes);
                var legacyRemoteKey = $"blobs/{bucketInfo.ProjectId}/{bucketInfo.Name}/{normalizedKey}";
                var blobId = DeterministicLegacyBlobId(legacyRemoteKey);
                var newStorageKey = $"blobs/{bucketInfo.ProjectId}/{blobId}";
                var legacyPath = Path.GetFullPath(Path.Combine(filesRoot, bucketInfo.ProjectId, bucketInfo.Name, normalizedKey));
                if (!legacyPath.StartsWith(filesRootPrefix, StringComparison.Ordinal))
                {
                    return ([], $"Legacy object '{doc.Id}' resolved outside the files root.");
                }

                string resolvedStorageKey;
                int resolvedState;
                uint? resolvedCrc32C = null;

                if (File.Exists(legacyPath))
                {
                    var expectedSha = rawSha.Length > 0 ? rawSha : null;
                    var putOutcome = await targetClient.PutFileAsync(
                        newStorageKey,
                        legacyPath,
                        new ObjectPutOptions(contentType, ExpectedSha256: expectedSha),
                        cancellationToken);
                    var (putResult, putError) = UnwrapLegacyPutOutcome(putOutcome, normalizedKey);
                    if (putError is not null || putResult is null)
                    {
                        return ([], putError ?? $"Failed to migrate legacy object '{normalizedKey}'.");
                    }

                    resolvedStorageKey = newStorageKey;
                    resolvedState = _storageConfig.Mode == StorageBackendMode.RemoteS3 ? BlobStateRemote : BlobStateLocal;
                    resolvedCrc32C = putResult.Value.Crc32C;
                    if (putResult.Value.SizeBytes >= 0)
                    {
                        sizeBytes = putResult.Value.SizeBytes;
                    }

                    if (rawSha.Length == 0 && putResult.Value.Sha256.Length == 64)
                    {
                        shaBytes = ParseSha256Bytes(putResult.Value.Sha256);
                        shaHex = Convert.ToHexStringLower(shaBytes);
                    }
                }
                else if (_objectStore.IsEnabled)
                {
                    var headOutcome = await _objectStore.HeadAsync(legacyRemoteKey, cancellationToken);
                    var headError = UnwrapLegacyHeadOutcome(headOutcome, normalizedKey, legacyRemoteKey, "object storage");
                    if (headError is not null)
                    {
                        return ([], headError);
                    }

                    resolvedStorageKey = legacyRemoteKey;
                    resolvedState = BlobStateRemote;
                }
                else
                {
                    var headOutcome = await targetClient.HeadAsync(legacyRemoteKey, cancellationToken);
                    var headError = UnwrapLegacyHeadOutcome(headOutcome, normalizedKey, legacyRemoteKey, "local blob store");
                    if (headError is not null)
                    {
                        return ([], headError);
                    }

                    resolvedStorageKey = legacyRemoteKey;
                    resolvedState = BlobStateLocal;
                }

                prepared.Add(new PreparedLegacyObject(
                    bucketId,
                    bucketInfo.ProjectId,
                    normalizedKey,
                    doc.Id,
                    blobId,
                    resolvedStorageKey,
                    contentType,
                    sizeBytes,
                    shaBytes,
                    shaHex,
                    resolvedCrc32C,
                    resolvedState,
                    doc.CreatedAt.ToUnixTimeMilliseconds(),
                    doc.UpdatedAt.ToUnixTimeMilliseconds()));
            }

            return (prepared, null);
        }
        finally
        {
            ownedLocalClient?.Dispose();
        }
    }

    private async ValueTask<string?> CleanupLegacyMirrorTasksAsync(CancellationToken cancellationToken)
    {
        var (tasks, readError) = await ReadAllLegacyDocumentsAsync(LegacyPendingS3PurgesCollection, cancellationToken);
        if (readError is not null)
        {
            return readError;
        }

        for (var i = 0; i < tasks.Count; i++)
        {
            var doc = tasks[i];
            if (!string.Equals(ReadOptionalString(doc, "kind"), LegacyMirrorBlobKind, StringComparison.Ordinal))
            {
                continue;
            }

            var deleted = await _engine.DeleteDocumentAsync(
                SystemStore.SystemDb,
                LegacyPendingS3PurgesCollection,
                doc.Id,
                cancellationToken);
            var deleteError = deleted switch
            {
                DocumentDeleted => null,
                DocumentNotFound => null,
                CollectionNotFound => null,
                ForeignKeyFailure fk => fk.Detail,
                StorageFailure s => s.Detail,
            };
            if (deleteError is not null)
            {
                return $"Failed to delete legacy mirror_blob task '{doc.Id}': {deleteError}";
            }
        }

        return null;
    }

    private ValueTask<CatalogUnitOutcome> MarkLegacyMigrationCompleteAsync(CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await WriteMetaLockedAsync(conn, tx, LegacyMigrationMetaKey, "1", ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to record file catalog migration marker: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private async ValueTask<(List<StoredDocument> Items, string? Error)> ReadAllLegacyDocumentsAsync(
        string collection,
        CancellationToken cancellationToken)
    {
        var all = new List<StoredDocument>();
        while (true)
        {
            var page = await _engine.QueryAsync(
                SystemStore.SystemDb,
                collection,
                new QueryRequest(Sort: [new SortSpec("id")], Limit: MigrationPageSize, Offset: all.Count, IncludeTotal: false),
                cancellationToken);
            var (batch, missing, error) = UnwrapLegacyPage(page);
            if (error is not null)
            {
                return ([], error);
            }

            if (missing)
            {
                return (all, null);
            }

            all.AddRange(batch);
            if (batch.Count < MigrationPageSize)
            {
                return (all, null);
            }
        }
    }

    private static string? UnwrapObjectKeyError(ObjectKeyOutcome outcome) =>
        outcome switch
        {
            ValidObjectKey => null,
            InvalidObjectKey invalid => invalid.Message,
        };

    private static (ObjectPutResult? Result, string? Error) UnwrapLegacyPutOutcome(ObjectPutOutcome outcome, string normalizedKey) =>
        outcome switch
        {
            ObjectPutResult res => (res, null),
            StorageError err => (null, $"Failed to migrate legacy object '{normalizedKey}': {err.Code}: {err.Detail}"),
        };

    private static string? UnwrapLegacyHeadOutcome(ObjectHeadOutcome outcome, string normalizedKey, string legacyRemoteKey, string storeName) =>
        outcome switch
        {
            ObjectHead => null,
            ObjectNotFound => $"Legacy object '{normalizedKey}' is missing from local disk and {storeName} ('{legacyRemoteKey}').",
            StorageError err => $"Failed to verify legacy object '{normalizedKey}' in {storeName}: {err.Code}: {err.Detail}",
        };

    private static (IReadOnlyList<StoredDocument> Batch, bool Missing, string? Error) UnwrapLegacyPage(QueryDocumentsOutcome page) =>
        page switch
        {
            QueryResponse resp => (resp.Items, false, null),
            CollectionNotFound => (Array.Empty<StoredDocument>(), true, null),
            EngineValidationFailure v => (Array.Empty<StoredDocument>(), false, v.Message),
            StorageFailure s => (Array.Empty<StoredDocument>(), false, s.Detail),
        };

    private static async ValueTask WriteMetaLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO catalog_meta (key, value)
            VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string DeterministicLegacyBlobId(string storageKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("legacy:" + storageKey));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static byte[] ParseSha256Bytes(string hex)
    {
        if (hex.Length == 64)
        {
            try
            {
                return Convert.FromHexString(hex);
            }
            catch (FormatException)
            {
            }
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(hex));
    }

    private static string? ReadOptionalString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long ReadOptionalLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : 0L;
}
