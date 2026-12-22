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
    private const int MigrationPageSize = 500;
    private const string LegacyBucketsCollection = "buckets";
    private const string LegacyObjectsCollection = "objects";
    private const string LegacyProjectsCollection = "projects";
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
        bool AwaitingPeers,
        long CreatedAtMs,
        long UpdatedAtMs);

    private async ValueTask<(List<PreparedLegacyObject> Items, List<string> Failures)> PrepareLegacyObjectsAsync(
        Dictionary<string, (string ProjectId, string Name, long CreatedAtMs)> bucketMap,
        List<StoredDocument> legacyObjects,
        CancellationToken cancellationToken)
    {
        var prepared = new List<PreparedLegacyObject>(legacyObjects.Count);
        var failures = new List<string>();
        if (legacyObjects.Count == 0)
        {
            return (prepared, failures);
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
                    failures.Add($"Legacy object '{doc.Id}' has invalid key '{rawObjectKey}': {keyError}");
                    continue;
                }

                var normalizedKey = candidateKey;
                var contentType = ReadOptionalString(doc, "content_type") ?? "application/octet-stream";
                var sizeBytes = Math.Max(0L, ReadOptionalLong(doc, "size_bytes"));
                var rawSha = ReadOptionalString(doc, "sha256") ?? string.Empty;
                var shaBytes = ParseSha256Bytes(rawSha);
                var shaHex = Convert.ToHexStringLower(shaBytes);
                var legacyRemoteKey = $"blobs/{bucketInfo.ProjectId}/{bucketInfo.Name}/{normalizedKey}";
                var bytesTag = rawSha.Length == 64 ? shaHex : "t" + doc.UpdatedAt.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
                var blobId = DeterministicLegacyBlobId(legacyRemoteKey + "#" + bytesTag);
                var newStorageKey = $"blobs/{bucketInfo.ProjectId}/{blobId}";
                var legacyPath = Path.GetFullPath(Path.Combine(filesRoot, bucketInfo.ProjectId, bucketInfo.Name, normalizedKey));
                if (!legacyPath.StartsWith(filesRootPrefix, StringComparison.Ordinal))
                {
                    failures.Add($"Legacy object '{doc.Id}' resolved outside the files root.");
                    continue;
                }

                string resolvedStorageKey;
                int resolvedState;
                var awaitingPeers = false;
                uint? resolvedCrc32C = null;

                var expectedSha = rawSha.Length > 0 ? rawSha : null;
                LegacyCopyOutcome copied = new FileCatalogNotFound($"Legacy object '{normalizedKey}' has no bytes on this node or in object storage.");
                if (File.Exists(legacyPath))
                {
                    copied = CopyOutcomeOf(await targetClient.PutFileAsync(
                        newStorageKey,
                        legacyPath,
                        new ObjectPutOptions(contentType, ExpectedSha256: expectedSha),
                        cancellationToken));
                }
                else if (_objectStore.IsEnabled)
                {
                    copied = await CopyLegacyRemoteAsync(legacyRemoteKey, newStorageKey, contentType, expectedSha, cancellationToken);
                    if (copied is FileCatalogStorageError readFailure)
                    {
                        failures.Add($"Failed to read legacy object '{normalizedKey}' from object storage: {readFailure.Message}");
                        continue;
                    }
                }

                if (copied is ObjectPutResult stored)
                {
                    resolvedStorageKey = newStorageKey;
                    resolvedState = _storageConfig.Mode == StorageBackendMode.RemoteS3 ? BlobStateRemote : BlobStateLocal;
                    resolvedCrc32C = stored.Crc32C;
                    if (stored.SizeBytes >= 0)
                    {
                        sizeBytes = stored.SizeBytes;
                    }

                    if (rawSha.Length == 0 && stored.Sha256.Length == 64)
                    {
                        shaBytes = ParseSha256Bytes(stored.Sha256);
                        shaHex = Convert.ToHexStringLower(shaBytes);
                    }
                }
                else
                {
                    if (copied is StorageError putError)
                    {
                        if (putError.Code == StorageError.UploadBudgetExhaustedCode)
                        {
                            RequeueLegacyReimport();
                        }

                        LogLegacyCopyFailed(_logger, normalizedKey, $"Failed to migrate legacy object '{normalizedKey}': {putError.Code}: {putError.Detail}");
                    }
                    else
                    {
                        LogLegacyBlobAwaitingPeers(_logger, normalizedKey, newStorageKey);
                    }

                    resolvedStorageKey = newStorageKey;
                    resolvedState = LocalBlobState;
                    awaitingPeers = true;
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
                    awaitingPeers,
                    doc.CreatedAt.ToUnixTimeMilliseconds(),
                    doc.UpdatedAt.ToUnixTimeMilliseconds()));
            }

            return (prepared, failures);
        }
        finally
        {
            ownedLocalClient?.Dispose();
        }
    }

    private async ValueTask<CatalogUnitOutcome> CleanupLegacyMirrorTasksAsync(CancellationToken cancellationToken)
    {
        var read = await ReadAllLegacyDocumentsAsync(LegacyPendingS3PurgesCollection, cancellationToken);
        if (read is FileCatalogStorageError readFailure)
        {
            return readFailure;
        }

        var tasks = DocumentsOf(read);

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
                ForeignKeyFailure fk => new FileCatalogStorageError($"Failed to delete legacy mirror_blob task '{doc.Id}': {fk.Detail}"),
                StorageFailure s => new FileCatalogStorageError($"Failed to delete legacy mirror_blob task '{doc.Id}': {s.Detail}"),
                DocumentDeleted => (FileCatalogStorageError?)null,
                DocumentNotFound => (FileCatalogStorageError?)null,
                CollectionNotFound => (FileCatalogStorageError?)null,
            };
            if (deleteError is { } failed)
            {
                return failed;
            }
        }

        return true;
    }

    private async ValueTask<LegacyDocumentsOutcome> ReadAllLegacyDocumentsAsync(
        string collection,
        CancellationToken cancellationToken)
    {
        var all = new List<StoredDocument>();
        string? cursor = null;
        while (true)
        {
            var page = await _engine.QueryAsync(
                SystemStore.SystemDb,
                collection,
                new QueryRequest(Sort: [new SortSpec("id")], Limit: MigrationPageSize, Cursor: cursor, IncludeTotal: false),
                cancellationToken);
            var unwrapped = UnwrapLegacyPage(page);
            var pageFailure = unwrapped switch
            {
                FileCatalogStorageError failure => failure,
                FileCatalogNotFound => (FileCatalogStorageError?)null,
                IReadOnlyList<StoredDocument> => (FileCatalogStorageError?)null,
            };
            if (pageFailure is { } failed)
            {
                return failed;
            }

            var batch = unwrapped switch
            {
                IReadOnlyList<StoredDocument> items => items,
                FileCatalogNotFound => null,
                FileCatalogStorageError => null,
            };
            if (batch is null)
            {
                return all;
            }

            all.AddRange(batch);
            cursor = page switch
            {
                QueryResponse response => response.NextCursor,
                CollectionNotFound => null,
                EngineValidationFailure => null,
                StorageFailure => null,
            };
            if (batch.Count < MigrationPageSize || cursor is null)
            {
                return all;
            }
        }
    }

    private async ValueTask<LegacyCopyOutcome> CopyLegacyRemoteAsync(
        string legacyRemoteKey,
        string targetKey,
        string contentType,
        string? expectedSha,
        CancellationToken cancellationToken)
    {
        var opened = await _objectStore.OpenReadAsync(legacyRemoteKey, cancellationToken: cancellationToken);
        return opened switch
        {
            ObjectStreamReader reader => CopyOutcomeOf(await PutFromReaderAsync(reader, targetKey, contentType, expectedSha, cancellationToken)),
            ObjectNotFound => new FileCatalogNotFound($"Legacy object '{legacyRemoteKey}' is not in object storage."),
            ObjectNotModified => new FileCatalogStorageError("the store answered not-modified to an unconditional read"),
            ObjectPreconditionFailed => new FileCatalogStorageError("the store reported a failed precondition on an unconditional read"),
            ObjectRangeNotSatisfiable => new FileCatalogStorageError("the store reported an unsatisfiable range on a full read"),
            StorageError err => new FileCatalogStorageError($"{err.Code}: {err.Detail}"),
        };
    }

    private static LegacyCopyOutcome CopyOutcomeOf(ObjectPutOutcome put) =>
        put switch
        {
            ObjectPutResult result => result,
            StorageError error => error,
        };

    private async ValueTask<ObjectPutOutcome> PutFromReaderAsync(
        ObjectStreamReader reader,
        string targetKey,
        string contentType,
        string? expectedSha,
        CancellationToken cancellationToken)
    {
        await using (reader)
        {
            return await _objectStore.PutStreamAsync(
                targetKey,
                reader.Content,
                new ObjectPutOptions(contentType, ContentLength: reader.Head.SizeBytes, ExpectedSha256: expectedSha),
                cancellationToken);
        }
    }

    private static string? UnwrapObjectKeyError(ObjectKeyOutcome outcome) =>
        outcome switch
        {
            ValidObjectKey => null,
            InvalidObjectKey invalid => invalid.Message,
        };

    [LoggerMessage(EventId = 4155, Level = LogLevel.Warning, Message = "Legacy object {Key} has no bytes on this node or in object storage; catalogued at {StorageKey} and fetched from replication peers")]
    private static partial void LogLegacyBlobAwaitingPeers(ILogger logger, string key, string storageKey);

    [LoggerMessage(EventId = 4193, Level = LogLevel.Warning, Message = "Copying the bytes of legacy object {Key} failed, so they will be fetched from replication peers: {Reason}")]
    private static partial void LogLegacyCopyFailed(ILogger logger, string key, string reason);

    private static LegacyPageOutcome UnwrapLegacyPage(QueryDocumentsOutcome page) =>
        page switch
        {
            QueryResponse resp => new LegacyPageOutcome(resp.Items),
            CollectionNotFound => new FileCatalogNotFound("The legacy collection does not exist."),
            EngineValidationFailure v => new FileCatalogStorageError(v.Message),
            StorageFailure s => new FileCatalogStorageError(s.Detail),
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

    private static long LegacyHlc(long unixMs) => Math.Max(1L, unixMs) << HlcLogicalBits;

    private static string DeterministicLegacyBlobId(string storageKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("legacy:" + storageKey));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static byte[] ParseSha256Bytes(string hex)
    {
        var bytes = new byte[32];
        return hex.Length == 64 && Convert.FromHexString(hex, bytes, out _, out var written) == System.Buffers.OperationStatus.Done && written == 32
            ? bytes
            : SHA256.HashData(Encoding.UTF8.GetBytes(hex));
    }

    private static string? ReadOptionalString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long ReadOptionalLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : 0L;
}
