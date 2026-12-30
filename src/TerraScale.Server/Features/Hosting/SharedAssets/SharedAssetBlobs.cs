using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Hosting.Files;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

public sealed class SharedAssetBlobs(
    SystemStore system,
    BillingStore billing,
    FileCatalogStore catalog,
    FileObjectService files,
    PeerDiscovery discovery,
    ReplicatedBlobSync blobSync,
    ReplicationCoordinator coordinator,
    TimeProvider timeProvider)
{
    public const string BucketName = AppBlobs.BucketName;
    public const int MaxDigests = AppBlobs.MaxDigests;

    private const int PointLookupThreshold = 32;

    private readonly union BucketResult(FileBucketRecord, HostingError);

    internal static string BlobPrefix(SharedAssetBundleKey key) => $"asset-bundles/{key.Id}/blobs/";

    internal static string BlobKey(SharedAssetBundleKey key, string sha256) => $"{BlobPrefix(key)}{sha256}";

    internal static bool IsValidKey(SharedAssetBundleKey? key) =>
        key is not null
        && Identifiers.IsValidDocumentId(key.ProjectId)
        && AppOrigins.IsValidName(key.Name);

    public async ValueTask<AppBlobMissingResult> MissingAsync(
        SharedAssetBundleKey key,
        IReadOnlyList<string> digests,
        CancellationToken cancellationToken)
    {
        var known = await MissingHereAsync(key, digests, cancellationToken).ConfigureAwait(false);
        if (known is not IReadOnlyList<string> { Count: > 0 } missing)
        {
            return known;
        }

        await coordinator.CatchUpFilesAsync(
            async token => await MissingHereAsync(key, missing, token).ConfigureAwait(false) is IReadOnlyList<string> { Count: 0 },
            cancellationToken).ConfigureAwait(false);
        return await MissingHereAsync(key, missing, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AppBlobMissingResult> MissingHereAsync(
        SharedAssetBundleKey key,
        IReadOnlyList<string> digests,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key))
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle key.");
        }

        if (digests is null || digests.Count > MaxDigests)
        {
            return SharedAssetErrors.Invalid($"At most {MaxDigests} digests may be checked at once.");
        }

        var unique = new List<string>(digests.Count);
        var seen = new HashSet<string>(digests.Count, StringComparer.Ordinal);
        for (var i = 0; i < digests.Count; i++)
        {
            var digest = digests[i];
            if (!AppBlobs.IsDigest(digest))
            {
                return SharedAssetErrors.Invalid("Invalid blob digest.");
            }

            if (seen.Add(digest))
            {
                unique.Add(digest);
            }
        }

        if (unique.Count == 0)
        {
            return Array.Empty<string>();
        }

        try
        {
            if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return SharedAssetErrors.Storage();
            }

            var bucketLookup = await catalog.GetBucketByNameAsync(key.ProjectId, BucketName, cancellationToken).ConfigureAwait(false);
            var bucket = bucketLookup switch
            {
                FileBucketRecord found => found,
                FileCatalogNotFound => null,
                FileCatalogStorageError => null,
            };
            if (bucket is null)
            {
                return bucketLookup switch
                {
                    FileCatalogNotFound => unique.ToArray(),
                    FileCatalogStorageError => SharedAssetErrors.Storage(),
                    FileBucketRecord => SharedAssetErrors.Storage(),
                };
            }

            if (unique.Count <= PointLookupThreshold)
            {
                var missing = new List<string>(unique.Count);
                for (var i = 0; i < unique.Count; i++)
                {
                    var digest = unique[i];
                    var found = await catalog.GetObjectByNameAsync(key.ProjectId, BucketName, BlobKey(key, digest), cancellationToken).ConfigureAwait(false);
                    switch (found)
                    {
                        case FileObjectRecord:
                            break;
                        case FileCatalogNotFound:
                            missing.Add(digest);
                            break;
                        case FileCatalogStorageError:
                            return SharedAssetErrors.Storage();
                    }
                }

                return missing;
            }

            var prefix = BlobPrefix(key);
            string? cursor = null;
            do
            {
                var pageOutcome = await catalog.ListObjectsAsync(bucket.Id, prefix, null, CursorPagination.MaxLimit, cursor, cancellationToken).ConfigureAwait(false);
                var page = pageOutcome switch
                {
                    FileObjectListPage found => found,
                    FileCatalogStorageError => null,
                };
                if (page is null)
                {
                    return SharedAssetErrors.Storage();
                }

                for (var i = 0; i < page.Items.Count; i++)
                {
                    var itemKey = page.Items[i].Key;
                    if (itemKey.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        seen.Remove(itemKey[prefix.Length..]);
                    }
                }

                if (seen.Count == 0)
                {
                    return Array.Empty<string>();
                }

                cursor = page.NextCursor;
            }
            while (cursor is not null);

            var remaining = new List<string>(seen.Count);
            for (var i = 0; i < unique.Count; i++)
            {
                if (seen.Contains(unique[i]))
                {
                    remaining.Add(unique[i]);
                }
            }

            return remaining;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SharedAssetErrors.Storage();
        }
    }

    public async ValueTask<AppBlobResult> PutAsync(
        SharedAssetBundleKey key,
        string sha256,
        Stream content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key) || !AppBlobs.IsDigest(sha256) || content is null || maxBytes <= 0)
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle blob.");
        }

        var objectKey = BlobKey(key, sha256);
        if (ObjectKeys.Validate(objectKey) is InvalidObjectKey)
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle blob.");
        }

        try
        {
            if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return SharedAssetErrors.Storage();
            }

            if (catalog.LocalWritesSealed)
            {
                return SharedAssetErrors.Storage();
            }

            var existingBucket = await catalog.GetBucketByNameAsync(key.ProjectId, BucketName, cancellationToken).ConfigureAwait(false);
            FileBucketRecord? bucket = existingBucket switch
            {
                FileBucketRecord found => found,
                FileCatalogNotFound => null,
                FileCatalogStorageError => null,
            };
            if (existingBucket is FileCatalogStorageError)
            {
                return SharedAssetErrors.Storage();
            }

            if (bucket is not null)
            {
                var existingLookup = await catalog.GetObjectByNameAsync(key.ProjectId, BucketName, objectKey, cancellationToken).ConfigureAwait(false);
                switch (existingLookup)
                {
                    case FileObjectRecord existing when string.Equals(existing.Sha256, sha256, StringComparison.Ordinal):
                        return existing.SizeBytes <= maxBytes
                            ? new AppBlob(existing.Sha256, existing.SizeBytes)
                            : SharedAssetErrors.Invalid("Blob exceeds the allowed size.");
                    case FileObjectRecord:
                        break;
                    case FileCatalogNotFound:
                        break;
                    case FileCatalogStorageError:
                        return SharedAssetErrors.Storage();
                }
            }

            var projectOutcome = await system.GetProjectAsync(key.ProjectId, cancellationToken).ConfigureAwait(false);
            var project = projectOutcome switch
            {
                ProjectInfo info => info,
                SystemNotFound => null,
                SystemStorageError => null,
            };
            if (project is null)
            {
                return projectOutcome switch
                {
                    SystemNotFound => SharedAssetErrors.NotFound(),
                    SystemStorageError => SharedAssetErrors.Storage(),
                    ProjectInfo => SharedAssetErrors.Storage(),
                };
            }

            FileBucketRecord resolvedBucket = null!;
            if (bucket is not null)
            {
                resolvedBucket = bucket;
            }
            else
            {
                var ensured = await EnsureBucketAsync(project, cancellationToken).ConfigureAwait(false);
                switch (ensured)
                {
                    case FileBucketRecord created:
                        resolvedBucket = created;
                        break;
                    case HostingError error:
                        return error;
                }
            }

            var reserved = await billing.ReserveUploadStorageAsync(
                project.OwnerId,
                key.ProjectId,
                declaredBytes: null,
                maxBytes,
                QuotaReservingStream.SliceBytes,
                releasedBytes: 0L,
                cancellationToken).ConfigureAwait(false);
            return reserved switch
            {
                UploadStorageReservation granted => await WriteBlobAsync(
                    key,
                    project.OwnerId,
                    resolvedBucket,
                    objectKey,
                    sha256,
                    content,
                    maxBytes,
                    granted.Reservation,
                    cancellationToken).ConfigureAwait(false),
                PlanLimitExceeded => new HostingError(StatusCodes.Status402PaymentRequired, "plan_limit_exceeded", "Project storage limit reached."),
                BillingStorageError => SharedAssetErrors.Storage(),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SharedAssetErrors.Storage();
        }
    }

    public async ValueTask<AppBlobReadResult> OpenAsync(
        SharedAssetBundleKey key,
        string sha256,
        long offset,
        long? length,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key) || !AppBlobs.IsDigest(sha256) || offset < 0 || length is < 0)
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle blob request.");
        }

        try
        {
            if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return SharedAssetErrors.Storage();
            }

            var lookup = await catalog.GetObjectByNameAsync(key.ProjectId, BucketName, BlobKey(key, sha256), cancellationToken).ConfigureAwait(false);
            var record = lookup switch
            {
                FileObjectRecord found => found,
                FileCatalogNotFound => null,
                FileCatalogStorageError => null,
            };
            if (record is null)
            {
                return lookup switch
                {
                    FileCatalogNotFound => SharedAssetErrors.BlobMissing("Asset blob was not found."),
                    FileCatalogStorageError => SharedAssetErrors.Storage(),
                    FileObjectRecord => SharedAssetErrors.Storage(),
                };
            }

            if (length == 0)
            {
                return offset <= record.SizeBytes
                    ? new AppBlobContent(Stream.Null, 0)
                    : SharedAssetErrors.Invalid("Byte range is out of bounds.");
            }

            ByteRange? range = null;
            if (offset > 0 || length is not null)
            {
                if (record.SizeBytes == 0)
                {
                    return offset == 0
                        ? new AppBlobContent(Stream.Null, 0)
                        : SharedAssetErrors.Invalid("Byte range is out of bounds.");
                }

                if (offset >= record.SizeBytes)
                {
                    return SharedAssetErrors.Invalid("Byte range is out of bounds.");
                }

                if (length is { } len)
                {
                    if (offset > long.MaxValue - (len - 1))
                    {
                        return SharedAssetErrors.Invalid("Byte range is out of bounds.");
                    }

                    range = new ByteRange(offset, offset + len - 1);
                }
                else
                {
                    range = new ByteRange(offset, null);
                }
            }

            return await OpenStreamAsync(record, range, allowFetch: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SharedAssetErrors.Storage();
        }
    }

    public async ValueTask<AppBlobListResult> ListAsync(
        SharedAssetBundleKey key,
        int limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key))
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle key.");
        }

        if (limit is < 1 or > CursorPagination.MaxLimit)
        {
            return SharedAssetErrors.Invalid($"Limit must be between 1 and {CursorPagination.MaxLimit}.");
        }

        if (cursor is { Length: > 0 } && (!FileCatalogStore.TryDecodeCursor(cursor, out _, out var isPrefix) || isPrefix))
        {
            return SharedAssetErrors.Invalid("Invalid blob cursor.");
        }

        try
        {
            if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return SharedAssetErrors.Storage();
            }

            var bucketLookup = await catalog.GetBucketByNameAsync(key.ProjectId, BucketName, cancellationToken).ConfigureAwait(false);
            var bucket = bucketLookup switch
            {
                FileBucketRecord found => found,
                FileCatalogNotFound => null,
                FileCatalogStorageError => null,
            };
            if (bucket is null)
            {
                return bucketLookup switch
                {
                    FileCatalogNotFound => new AppBlobPage([], null),
                    FileCatalogStorageError => SharedAssetErrors.Storage(),
                    FileBucketRecord => SharedAssetErrors.Storage(),
                };
            }

            var prefix = BlobPrefix(key);
            var pageOutcome = await catalog.ListObjectsAsync(bucket.Id, prefix, null, limit, cursor, cancellationToken).ConfigureAwait(false);
            var page = pageOutcome switch
            {
                FileObjectListPage found => found,
                FileCatalogStorageError => null,
            };
            if (page is null)
            {
                return SharedAssetErrors.Storage();
            }

            var items = new List<AppBlobEntry>(page.Items.Count);
            for (var i = 0; i < page.Items.Count; i++)
            {
                var record = page.Items[i];
                if (!record.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var digest = record.Key[prefix.Length..];
                if (!AppBlobs.IsDigest(digest))
                {
                    continue;
                }

                items.Add(new AppBlobEntry(digest, record.SizeBytes, record.UpdatedAt));
            }

            return new AppBlobPage(items, page.NextCursor);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SharedAssetErrors.Storage();
        }
    }

    public async ValueTask<HostingResult> DeleteAsync(SharedAssetBundleKey key, string sha256, CancellationToken cancellationToken)
    {
        if (!IsValidKey(key) || !AppBlobs.IsDigest(sha256))
        {
            return SharedAssetErrors.Invalid("Invalid asset bundle blob request.");
        }

        try
        {
            if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return SharedAssetErrors.Storage();
            }

            if (catalog.LocalWritesSealed)
            {
                return SharedAssetErrors.Storage();
            }

            var bucketLookup = await catalog.GetBucketByNameAsync(key.ProjectId, BucketName, cancellationToken).ConfigureAwait(false);
            var bucket = bucketLookup switch
            {
                FileBucketRecord found => found,
                FileCatalogNotFound => null,
                FileCatalogStorageError => null,
            };
            if (bucket is null)
            {
                return bucketLookup switch
                {
                    FileCatalogNotFound => SharedAssetErrors.NotFound(),
                    FileCatalogStorageError => SharedAssetErrors.Storage(),
                    FileBucketRecord => SharedAssetErrors.Storage(),
                };
            }

            var deleted = await catalog.DeleteObjectAsync(bucket.Id, BlobKey(key, sha256), new ObjectWriteConditions(default, default, null), cancellationToken).ConfigureAwait(false);
            return deleted switch
            {
                DeletedObjectResult => await CompleteDeleteAsync(key.ProjectId, cancellationToken).ConfigureAwait(false),
                FileCatalogNotFound => SharedAssetErrors.NotFound(),
                FileCatalogPreconditionFailed => SharedAssetErrors.Conflict(),
                FileCatalogStorageError => SharedAssetErrors.Storage(),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SharedAssetErrors.Storage();
        }
    }

    public async ValueTask<int> DeleteAllAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        var deleted = 0;
        string? cursor = null;
        do
        {
            var listed = await ListAsync(key, CursorPagination.MaxLimit, cursor, cancellationToken).ConfigureAwait(false);
            if (listed is not AppBlobPage page)
            {
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                if (await DeleteAsync(key, page.Items[i].Sha256, cancellationToken).ConfigureAwait(false) is HostingSuccess)
                {
                    deleted++;
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return deleted;
    }

    private async ValueTask<HostingResult> CompleteDeleteAsync(string projectId, CancellationToken cancellationToken)
    {
        if (await system.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is ProjectInfo project)
        {
            billing.InvalidateProjectStorageQuota(project.OwnerId, projectId);
        }

        files.SignalDeleteJobs();
        return new HostingSuccess();
    }

    private async ValueTask<AppBlobResult> WriteBlobAsync(
        SharedAssetBundleKey key,
        string ownerId,
        FileBucketRecord bucket,
        string objectKey,
        string expectedSha256,
        Stream content,
        long maxBytes,
        StorageReservation reservation,
        CancellationToken cancellationToken)
    {
        var blobId = Ulid.NewUlid(timeProvider.GetUtcNow()).ToString();
        var storageKey = $"blobs/{key.ProjectId}/{blobId}";
        var putOptions = new ObjectPutOptions(
            ObjectContentTypes.Default,
            ContentLength: null,
            MaxBytes: maxBytes,
            ExpectedSha256: expectedSha256,
            Metadata: null,
            ComputeCrc32C: files.IsRemoteEnabled,
            SkipSidecar: true,
            Upload: ObjectUploadClass.Customer);

        await using var quotaStream = new QuotaReservingStream(
            content,
            billing,
            ownerId,
            key.ProjectId,
            maxBytes,
            reservation,
            leaveOpen: true);

        try
        {
            var uploaded = await files.BlobClient.PutStreamAsync(storageKey, quotaStream, putOptions, cancellationToken).ConfigureAwait(false);
            return uploaded switch
            {
                ObjectPutResult put when !string.Equals(put.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase) =>
                    await CleanupAndFailAsync(storageKey, blobId, SharedAssetErrors.Invalid("Blob SHA-256 digest does not match.")).ConfigureAwait(false),
                ObjectPutResult put => await CommitBlobAsync(key, bucket, objectKey, expectedSha256, blobId, storageKey, put, cancellationToken).ConfigureAwait(false),
                StorageError { Code: StorageError.ChecksumMismatchCode } => SharedAssetErrors.Invalid("Blob SHA-256 digest does not match."),
                StorageError { Code: StorageError.TooLargeCode } => SharedAssetErrors.Invalid("Blob exceeds the allowed size."),
                StorageError { Code: StorageError.InvalidKeyCode } => SharedAssetErrors.Invalid("Invalid asset bundle blob."),
                StorageError => SharedAssetErrors.Storage(),
            };
        }
        catch (StorageLimitExceededException)
        {
            await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
            return new HostingError(StatusCodes.Status402PaymentRequired, "plan_limit_exceeded", "Project storage limit reached.");
        }
        catch (StorageReservationErrorException)
        {
            await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
            return SharedAssetErrors.Storage();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                return SharedAssetErrors.Storage();
            }

            throw;
        }
    }

    private async ValueTask<AppBlobResult> CommitBlobAsync(
        SharedAssetBundleKey key,
        FileBucketRecord bucket,
        string objectKey,
        string expectedSha256,
        string blobId,
        string storageKey,
        ObjectPutResult put,
        CancellationToken cancellationToken)
    {
        var input = new CommitObjectInput(
            key.ProjectId,
            bucket.Id,
            bucket.Name,
            objectKey,
            blobId,
            storageKey,
            ObjectContentTypes.Default,
            put.SizeBytes,
            Convert.FromHexString(put.Sha256),
            put.Sha256,
            $"\"{put.Sha256}\"",
            put.Crc32C,
            files.IsRemoteEnabled,
            new ObjectWriteConditions(default, "*", null),
            MinimumReplacedBytes: 0L);

        var committed = await catalog.CommitObjectAsync(input, isFreshBlob: true, CancellationToken.None).ConfigureAwait(false);
        return committed switch
        {
            CommitObjectResult ok => await FinishCommitAsync(bucket.Id, objectKey, expectedSha256, ok).ConfigureAwait(false),
            FileCatalogPreconditionFailed => await ResolveRaceAsync(key, objectKey, expectedSha256, storageKey, blobId, cancellationToken).ConfigureAwait(false),
            FileCatalogConflict => await CleanupAndFailAsync(storageKey, blobId, SharedAssetErrors.Conflict()).ConfigureAwait(false),
            FileCatalogNotFound => await CleanupAndFailAsync(storageKey, blobId, SharedAssetErrors.NotFound()).ConfigureAwait(false),
            FileCatalogStorageError => await CleanupAndFailAsync(storageKey, blobId, SharedAssetErrors.Storage()).ConfigureAwait(false),
        };
    }

    private async ValueTask<AppBlobResult> FinishCommitAsync(
        string bucketId,
        string objectKey,
        string expectedSha256,
        CommitObjectResult ok)
    {
        if (!string.Equals(ok.Object.Sha256, expectedSha256, StringComparison.Ordinal))
        {
            _ = await catalog.DeleteObjectAsync(bucketId, objectKey, new ObjectWriteConditions(default, default, null), CancellationToken.None).ConfigureAwait(false);
            files.SignalDeleteJobs();
            return SharedAssetErrors.Invalid("Blob SHA-256 digest does not match.");
        }

        if (ok.ReplacedStorageKey is not null)
        {
            files.SignalDeleteJobs();
        }

        return new AppBlob(ok.Object.Sha256, ok.Object.SizeBytes);
    }

    private async ValueTask<AppBlobResult> ResolveRaceAsync(
        SharedAssetBundleKey key,
        string objectKey,
        string expectedSha256,
        string storageKey,
        string blobId,
        CancellationToken cancellationToken)
    {
        await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
        return await catalog.GetObjectByNameAsync(key.ProjectId, BucketName, objectKey, cancellationToken).ConfigureAwait(false) switch
        {
            FileObjectRecord winner when string.Equals(winner.Sha256, expectedSha256, StringComparison.Ordinal) =>
                new AppBlob(winner.Sha256, winner.SizeBytes),
            FileObjectRecord => SharedAssetErrors.Conflict(),
            FileCatalogNotFound => SharedAssetErrors.Conflict(),
            FileCatalogStorageError => SharedAssetErrors.Storage(),
        };
    }

    private async ValueTask<AppBlobResult> CleanupAndFailAsync(string storageKey, string blobId, HostingError error)
    {
        await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
        return error;
    }

    private async ValueTask CleanupOrphanedBlobAsync(string storageKey, string blobId)
    {
        var deleted = await files.BlobClient.DeleteAsync(storageKey, CancellationToken.None).ConfigureAwait(false);
        if (deleted is StorageError)
        {
            _ = await catalog.EnqueueJobAsync(StorageJobKind.DeleteBlob, storageKey, blobId, CancellationToken.None).ConfigureAwait(false);
            files.SignalJobs();
        }
    }

    private async ValueTask<AppBlobReadResult> OpenStreamAsync(
        FileObjectRecord record,
        ByteRange? range,
        bool allowFetch,
        CancellationToken cancellationToken) =>
        await files.OpenReadStreamAsync(record, range, cancellationToken).ConfigureAwait(false) switch
        {
            FileDownloadStream download => new AppBlobContent(new OwnedDownloadStream(download), download.ContentLength),
            FileBlobNotFound when allowFetch => await blobSync.FetchForReadAsync(record, cancellationToken).ConfigureAwait(false) switch
            {
                BlobFetched => await OpenStreamAsync(record, range, allowFetch: false, cancellationToken).ConfigureAwait(false),
                BlobFetchPending => SharedAssetErrors.Storage(),
                BlobFetchFailed => SharedAssetErrors.Storage(),
            },
            FileBlobNotFound => SharedAssetErrors.Storage(),
            FileBlobRangeNotSatisfiable => SharedAssetErrors.Invalid("Byte range is out of bounds."),
            FileBlobInvalidKey => SharedAssetErrors.Invalid("Invalid asset bundle blob."),
            FileBlobIoFailure => SharedAssetErrors.Storage(),
        };

    private async ValueTask<BucketResult> EnsureBucketAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        using var gate = await billing.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken).ConfigureAwait(false);
        return await catalog.GetBucketByNameAsync(project.Id, BucketName, cancellationToken).ConfigureAwait(false) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogNotFound => await CreateBucketAsync(project.Id, cancellationToken).ConfigureAwait(false),
            FileCatalogStorageError => SharedAssetErrors.Storage(),
        };
    }

    private async ValueTask<BucketResult> CreateBucketAsync(string projectId, CancellationToken cancellationToken) =>
        await catalog.CreateBucketAsync(projectId, BucketName, cancellationToken).ConfigureAwait(false) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogConflict => await catalog.GetBucketByNameAsync(projectId, BucketName, cancellationToken).ConfigureAwait(false) switch
            {
                FileBucketRecord existing => existing,
                FileCatalogNotFound => SharedAssetErrors.Conflict(),
                FileCatalogStorageError => SharedAssetErrors.Storage(),
            },
            FileCatalogValidation => SharedAssetErrors.Storage(),
            FileCatalogStorageError => SharedAssetErrors.Storage(),
        };

    private sealed class OwnedDownloadStream(FileDownloadStream download) : ForwardReadStream
    {
        private readonly Stream _inner = download.Content;
        private int _disposed;

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                download.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await download.DisposeAsync().ConfigureAwait(false);
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
