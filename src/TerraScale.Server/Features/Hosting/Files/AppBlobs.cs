using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Hosting.Files;

public sealed class AppBlobs(
    SystemStore system,
    BillingStore billing,
    FileCatalogStore catalog,
    FileObjectService files,
    PeerDiscovery discovery,
    ReplicatedBlobSync blobSync,
    ReplicationCoordinator coordinator,
    TimeProvider timeProvider) : IAppBlobs
{
    public const string BucketName = "hosted_apps";
    public const int MaxDigests = 10_000;

    private const int PointLookupThreshold = 32;

    private readonly union BucketResult(FileBucketRecord, HostingError);

    internal static string BlobPrefix(AppKey key) => $"applications/{key.Id}/blobs/";

    internal static string BlobKey(AppKey key, string sha256) => $"{BlobPrefix(key)}{sha256}";

    internal static bool IsValidKey(AppKey? key) =>
        key is not null
        && Identifiers.IsValidDocumentId(key.ProjectId)
        && AppOrigins.IsValidName(key.Name);

    internal static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static async ValueTask<bool> IsCatalogReadyAsync(
        FileCatalogStore catalog,
        PeerDiscovery discovery,
        CancellationToken cancellationToken)
    {
        if (catalog.FileRoutesOpenLatched)
        {
            return true;
        }

        var peers = discovery.GetPeers();
        var contacts = new FilePeerContact[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            contacts[i] = new FilePeerContact(peers[i].Node, discovery.FirstContactAt(peers[i].Node));
        }

        return await catalog.ReadinessAsync(contacts, cancellationToken).ConfigureAwait(false) switch
        {
            FileRoutesOpen => true,
            FileRoutesImporting => false,
            FileRoutesSyncing => false,
        };
    }

    public async ValueTask<AppBlobMissingResult> MissingAsync(
        AppKey key,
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
        AppKey key,
        IReadOnlyList<string> digests,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key))
        {
            return HostingError.Invalid("Invalid application key.");
        }

        if (digests is null || digests.Count > MaxDigests)
        {
            return HostingError.Invalid($"At most {MaxDigests} digests may be checked at once.");
        }

        var unique = new List<string>(digests.Count);
        var seen = new HashSet<string>(digests.Count, StringComparer.Ordinal);
        for (var i = 0; i < digests.Count; i++)
        {
            var digest = digests[i];
            if (!IsDigest(digest))
            {
                return HostingError.Invalid("Invalid blob digest.");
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
            if (!await IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return HostingError.Storage();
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
                    FileCatalogStorageError => HostingError.Storage(),
                    FileBucketRecord => HostingError.Storage(),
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
                            return HostingError.Storage();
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
                    return HostingError.Storage();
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
            return HostingError.Storage();
        }
    }

    public async ValueTask<AppBlobResult> PutAsync(
        AppKey key,
        string sha256,
        Stream content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key) || !IsDigest(sha256) || content is null || maxBytes <= 0)
        {
            return HostingError.Invalid("Invalid application blob.");
        }

        var objectKey = BlobKey(key, sha256);
        if (ObjectKeys.Validate(objectKey) is InvalidObjectKey)
        {
            return HostingError.Invalid("Invalid application blob.");
        }

        try
        {
            if (!await IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return HostingError.Storage();
            }

            if (catalog.LocalWritesSealed)
            {
                return HostingError.Storage();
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
                return HostingError.Storage();
            }

            if (bucket is not null)
            {
                var existingLookup = await catalog.GetObjectByNameAsync(key.ProjectId, BucketName, objectKey, cancellationToken).ConfigureAwait(false);
                switch (existingLookup)
                {
                    case FileObjectRecord existing when string.Equals(existing.Sha256, sha256, StringComparison.Ordinal):
                        return existing.SizeBytes <= maxBytes
                            ? new AppBlob(existing.Sha256, existing.SizeBytes)
                            : HostingError.Invalid("Blob exceeds the allowed size.");
                    case FileObjectRecord:
                        break;
                    case FileCatalogNotFound:
                        break;
                    case FileCatalogStorageError:
                        return HostingError.Storage();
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
                    SystemNotFound => HostingError.Missing(),
                    SystemStorageError => HostingError.Storage(),
                    ProjectInfo => HostingError.Storage(),
                };
            }

            FileBucketRecord resolvedBucket;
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
                    default:
                        return HostingError.Storage();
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
                PlanLimitExceeded => new HostingError(402, "plan_limit_exceeded", "Project storage limit reached."),
                BillingStorageError => HostingError.Storage(),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostingError.Storage();
        }
    }

    public async ValueTask<AppBlobReadResult> OpenAsync(
        AppKey key,
        string sha256,
        long offset,
        long? length,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key) || !IsDigest(sha256) || offset < 0 || length is < 0)
        {
            return HostingError.Invalid("Invalid application blob request.");
        }

        try
        {
            if (!await IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return HostingError.Storage();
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
                    FileCatalogNotFound => HostingError.Missing(),
                    FileCatalogStorageError => HostingError.Storage(),
                    FileObjectRecord => HostingError.Storage(),
                };
            }

            if (length == 0)
            {
                return offset <= record.SizeBytes
                    ? new AppBlobContent(Stream.Null, 0)
                    : HostingError.Invalid("Byte range is out of bounds.");
            }

            ByteRange? range = null;
            if (offset > 0 || length is not null)
            {
                if (record.SizeBytes == 0)
                {
                    return offset == 0
                        ? new AppBlobContent(Stream.Null, 0)
                        : HostingError.Invalid("Byte range is out of bounds.");
                }

                if (offset >= record.SizeBytes)
                {
                    return HostingError.Invalid("Byte range is out of bounds.");
                }

                if (length is { } len)
                {
                    if (offset > long.MaxValue - (len - 1))
                    {
                        return HostingError.Invalid("Byte range is out of bounds.");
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
            return HostingError.Storage();
        }
    }

    public async ValueTask<AppBlobListResult> ListAsync(
        AppKey key,
        int limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(key))
        {
            return HostingError.Invalid("Invalid application key.");
        }

        if (limit is < 1 or > CursorPagination.MaxLimit)
        {
            return HostingError.Invalid($"Limit must be between 1 and {CursorPagination.MaxLimit}.");
        }

        if (cursor is { Length: > 0 } && (!FileCatalogStore.TryDecodeCursor(cursor, out _, out var isPrefix) || isPrefix))
        {
            return HostingError.Invalid("Invalid blob cursor.");
        }

        try
        {
            if (!await IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return HostingError.Storage();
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
                    FileCatalogStorageError => HostingError.Storage(),
                    FileBucketRecord => HostingError.Storage(),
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
                return HostingError.Storage();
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
                if (!IsDigest(digest))
                {
                    continue;
                }

                items.Add(new AppBlobEntry(digest, record.SizeBytes, record.UpdatedAt));
            }

            return new AppBlobPage(items, page.NextCursor);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostingError.Storage();
        }
    }

    public async ValueTask<HostingResult> DeleteAsync(AppKey key, string sha256, CancellationToken cancellationToken)
    {
        if (!IsValidKey(key) || !IsDigest(sha256))
        {
            return HostingError.Invalid("Invalid application blob request.");
        }

        try
        {
            if (!await IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return HostingError.Storage();
            }

            if (catalog.LocalWritesSealed)
            {
                return HostingError.Storage();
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
                    FileCatalogNotFound => HostingError.Missing(),
                    FileCatalogStorageError => HostingError.Storage(),
                    FileBucketRecord => HostingError.Storage(),
                };
            }

            var deleted = await catalog.DeleteObjectAsync(bucket.Id, BlobKey(key, sha256), new ObjectWriteConditions(default, default, null), cancellationToken).ConfigureAwait(false);
            return deleted switch
            {
                DeletedObjectResult => await CompleteDeleteAsync(key.ProjectId, cancellationToken).ConfigureAwait(false),
                FileCatalogNotFound => HostingError.Missing(),
                FileCatalogPreconditionFailed => HostingError.Conflict(),
                FileCatalogStorageError => HostingError.Storage(),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostingError.Storage();
        }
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
        AppKey key,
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
                ObjectPutResult when content is TerraScale.Hosting.BoundedReadStream { Exceeded: true }
                    or BoundedGzipStream { AnyExceeded: true } or BoundedGzipStream { InvalidData: true } =>
                    await CleanupAndFailAsync(storageKey, blobId, HostingError.Invalid("Invalid application blob stream.")).ConfigureAwait(false),
                ObjectPutResult put when !string.Equals(put.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase) =>
                    await CleanupAndFailAsync(storageKey, blobId, HostingError.Invalid("Blob SHA-256 digest does not match.")).ConfigureAwait(false),
                ObjectPutResult put => await CommitBlobAsync(key, bucket, objectKey, expectedSha256, blobId, storageKey, put, cancellationToken).ConfigureAwait(false),
                StorageError { Code: StorageError.ChecksumMismatchCode } => HostingError.Invalid("Blob SHA-256 digest does not match."),
                StorageError { Code: StorageError.TooLargeCode } => HostingError.Invalid("Blob exceeds the allowed size."),
                StorageError { Code: StorageError.InvalidKeyCode } => HostingError.Invalid("Invalid application blob."),
                StorageError => HostingError.Storage(),
            };
        }
        catch (StorageLimitExceededException)
        {
            await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
            return new HostingError(402, "plan_limit_exceeded", "Project storage limit reached.");
        }
        catch (StorageReservationErrorException)
        {
            await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
            return HostingError.Storage();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await CleanupOrphanedBlobAsync(storageKey, blobId).ConfigureAwait(false);
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                return HostingError.Storage();
            }

            throw;
        }
    }

    private async ValueTask<AppBlobResult> CommitBlobAsync(
        AppKey key,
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
            FileCatalogConflict => await CleanupAndFailAsync(storageKey, blobId, HostingError.Conflict()).ConfigureAwait(false),
            FileCatalogNotFound => await CleanupAndFailAsync(storageKey, blobId, HostingError.Missing()).ConfigureAwait(false),
            FileCatalogStorageError => await CleanupAndFailAsync(storageKey, blobId, HostingError.Storage()).ConfigureAwait(false),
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
            return HostingError.Invalid("Blob SHA-256 digest does not match.");
        }

        if (ok.ReplacedStorageKey is not null)
        {
            files.SignalDeleteJobs();
        }

        return new AppBlob(ok.Object.Sha256, ok.Object.SizeBytes);
    }

    private async ValueTask<AppBlobResult> ResolveRaceAsync(
        AppKey key,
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
            FileObjectRecord => HostingError.Conflict(),
            FileCatalogNotFound => HostingError.Conflict(),
            FileCatalogStorageError => HostingError.Storage(),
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
                BlobFetchPending => HostingError.Storage(),
                BlobFetchFailed => HostingError.Storage(),
            },
            FileBlobNotFound => HostingError.Storage(),
            FileBlobRangeNotSatisfiable => HostingError.Invalid("Byte range is out of bounds."),
            FileBlobInvalidKey => HostingError.Invalid("Invalid application blob."),
            FileBlobIoFailure => HostingError.Storage(),
        };

    private async ValueTask<BucketResult> EnsureBucketAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        using var gate = await billing.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken).ConfigureAwait(false);
        return await catalog.GetBucketByNameAsync(project.Id, BucketName, cancellationToken).ConfigureAwait(false) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogNotFound => await CreateBucketAsync(project.Id, cancellationToken).ConfigureAwait(false),
            FileCatalogStorageError => HostingError.Storage(),
        };
    }

    private async ValueTask<BucketResult> CreateBucketAsync(string projectId, CancellationToken cancellationToken) =>
        await catalog.CreateBucketAsync(projectId, BucketName, cancellationToken).ConfigureAwait(false) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogConflict => await catalog.GetBucketByNameAsync(projectId, BucketName, cancellationToken).ConfigureAwait(false) switch
            {
                FileBucketRecord existing => existing,
                FileCatalogNotFound => HostingError.Conflict(),
                FileCatalogStorageError => HostingError.Storage(),
            },
            FileCatalogValidation => HostingError.Storage(),
            FileCatalogStorageError => HostingError.Storage(),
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
