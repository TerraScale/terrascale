using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public sealed record BlobEvictionPassResult(int Scanned, int Evicted, long BytesFreed);

public readonly record struct BlobHydrated(string Key, long SizeBytes);

public readonly union BlobHydrateOutcome(BlobHydrated, BlobNotFound, BlobInvalidKey, BlobIoFailure);

public sealed partial class TieredBlobStore : IDisposable
{
    public const string Sha256MetadataKey = "sha256";

    private const int DeleteListBatch = 1000;

    private readonly FileBlobStore local;
    private readonly S3ObjectClient s3;
    private readonly TieredStorageConfig config;
    private readonly SecurityConfig security;
    private readonly PendingS3TaskStore pending;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<TieredBlobStore> logger;
    private readonly string _root;
    private readonly KeyedGatePool _hydrationGates = new();
    private readonly IDisposable _subscription;

    public TieredBlobStore(
        FileBlobStore local,
        S3ObjectClient s3,
        TieredStorageConfig config,
        ServerConfig serverConfig,
        SecurityConfig security,
        PendingS3TaskStore pending,
        PlatformEventBus bus,
        TimeProvider timeProvider,
        ILogger<TieredBlobStore> logger)
    {
        this.local = local;
        this.s3 = s3;
        this.config = config;
        this.security = security;
        this.pending = pending;
        this.timeProvider = timeProvider;
        this.logger = logger;
        _root = Path.GetFullPath(Path.Combine(serverConfig.DataDirectory, "files"));
        _subscription = bus.Subscribe(OnPlatformEvent);
    }

    public bool IsEnabled => config.BlobEnabled && s3.IsEnabled;

    public void Dispose()
    {
        _subscription.Dispose();
        _hydrationGates.Dispose();
    }

    public static string ObjectKey(string projectId, string bucket, string key) =>
        $"blobs/{projectId}/{bucket}/{NormalizeKey(key)}";

    public async ValueTask<WriteBlobOutcome> WriteAsync(
        string projectId,
        string bucket,
        string key,
        Stream content,
        CancellationToken cancellationToken)
    {
        var written = await local.WriteAsync(projectId, bucket, key, content, cancellationToken);
        if (IsEnabled && written is BlobWritten blob && TryResolveLocalPath(projectId, bucket, key, out var path))
        {
            var mirrored = await MirrorAsync(projectId, bucket, key, path, blob.Sha256, cancellationToken);
            if (mirrored is { } reason)
            {
                var remoteKey = ObjectKey(projectId, bucket, key);
                LogMirrorFailed(logger, remoteKey, reason);
                await pending.EnqueueAsync(PendingS3TaskKind.MirrorBlob, MirrorTarget(projectId, bucket, key), reason, CancellationToken.None);
            }
        }

        return written;
    }

    public async ValueTask<OpenBlobOutcome> OpenReadWithHeadAsync(
        string projectId,
        string bucket,
        string key,
        int headLength,
        CancellationToken cancellationToken)
    {
        var opened = await local.OpenReadWithHeadAsync(projectId, bucket, key, headLength, cancellationToken);
        var missingLocally = opened switch
        {
            BlobNotFound => true,
            OpenedBlob => false,
            BlobInvalidKey => false,
            BlobIoFailure => false,
        };
        if (!missingLocally || !IsEnabled)
        {
            Touch(projectId, bucket, key);
            return opened;
        }

        var hydrated = await HydrateAsync(projectId, bucket, key, cancellationToken);
        return hydrated switch
        {
            BlobHydrated => await local.OpenReadWithHeadAsync(projectId, bucket, key, headLength, cancellationToken),
            BlobNotFound missing => missing,
            BlobInvalidKey invalid => invalid,
            BlobIoFailure failure => failure,
        };
    }

    public async ValueTask<ReadBlobOutcome> OpenReadAsync(
        string projectId,
        string bucket,
        string key,
        CancellationToken cancellationToken)
    {
        var opened = local.OpenRead(projectId, bucket, key);
        var missingLocally = opened switch
        {
            BlobNotFound => true,
            Stream => false,
            BlobInvalidKey => false,
            BlobIoFailure => false,
        };
        if (!missingLocally || !IsEnabled)
        {
            Touch(projectId, bucket, key);
            return opened;
        }

        var hydrated = await HydrateAsync(projectId, bucket, key, cancellationToken);
        return hydrated switch
        {
            BlobHydrated => local.OpenRead(projectId, bucket, key),
            BlobNotFound missing => missing,
            BlobInvalidKey invalid => invalid,
            BlobIoFailure failure => failure,
        };
    }

    public async ValueTask<BlobHydrateOutcome> HydrateAsync(
        string projectId,
        string bucket,
        string key,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLocalPath(projectId, bucket, key, out var path))
        {
            return new BlobInvalidKey("Invalid object key.");
        }

        await using var gate = await _hydrationGates.AcquireAsync(path, cancellationToken);
        if (ReadFileStamp(path) is { } existing)
        {
            return new BlobHydrated(key, existing.Length);
        }

        var remoteKey = ObjectKey(projectId, bucket, key);
        var head = await s3.HeadObjectAsync(remoteKey, cancellationToken);
        if (head is S3NotFound)
        {
            return new BlobNotFound(key);
        }

        if (head is S3Error headError)
        {
            return new BlobIoFailure($"Reading blob metadata from object storage failed: {headError.Code} {headError.Detail}");
        }

        var meta = head switch
        {
            S3ObjectMeta found => found,
            S3NotFound => default,
            S3Error => default,
        };
        var limit = Math.Min(security.MaxObjectBytes, config.MaxSnapshotBytes);
        if (meta.SizeBytes > limit)
        {
            return new BlobIoFailure($"Blob exceeds the {limit}-byte hydration limit.");
        }

        var tempPath = $"{path}.{Ulid.NewUlid(timeProvider.GetUtcNow())}.hydrate.tmp";
        try
        {
            var downloaded = await s3.GetObjectToFileAsync(remoteKey, tempPath, limit, cancellationToken);
            return downloaded switch
            {
                S3ObjectDownloaded file => Install(file, path, meta, key),
                S3NotFound => new BlobNotFound(key),
                S3Error { Code: S3Error.InvalidKeyCode } error => new BlobInvalidKey(error.Detail),
                S3Error error => new BlobIoFailure($"Hydrating blob from object storage failed: {error.Code} {error.Detail}"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BlobIoFailure($"Hydrating blob failed: {ex.Message}");
        }
        finally
        {
            S3Streams.DeleteQuietly(tempPath);
        }
    }

    private BlobHydrateOutcome Install(S3ObjectDownloaded file, string path, S3ObjectMeta meta, string key)
    {
        var expected = meta.Metadata.TryGetValue(Sha256MetadataKey, out var recorded) ? recorded : null;
        var actual = file.Sha256.Length > 0 ? file.Sha256 : null;
        if (expected is { Length: > 0 } && actual is not null && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            LogHydrateChecksumMismatch(logger, key, expected, actual);
            return new BlobIoFailure("Hydrated blob failed SHA-256 verification.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _root);
        File.Move(file.FilePath, path, overwrite: false);
        return new BlobHydrated(key, file.SizeBytes);
    }

    public async ValueTask<S3DeleteOutcome> DeleteObjectAsync(
        string projectId,
        string bucket,
        string key,
        CancellationToken cancellationToken)
    {
        local.DeleteObject(projectId, bucket, key);
        if (!s3.IsEnabled || !config.BlobEnabled)
        {
            return new S3Deleted(key);
        }

        return await s3.DeleteObjectAsync(ObjectKey(projectId, bucket, key), cancellationToken);
    }

    public async ValueTask<S3DeleteOutcome> DeleteBucketAsync(string projectId, string bucket, CancellationToken cancellationToken)
    {
        local.DeleteBucket(projectId, bucket);
        if (!s3.IsEnabled || !config.BlobEnabled)
        {
            return new S3Deleted(bucket);
        }

        var prefix = $"blobs/{projectId}/{bucket}/";
        while (true)
        {
            var listed = await s3.ListObjectsAsync(prefix, DeleteListBatch, cancellationToken);
            var listFailure = listed switch
            {
                S3ObjectList => (S3Error?)null,
                S3Error listError => listError,
            };
            if (listFailure is { } failedList)
            {
                return failedList;
            }

            var page = listed switch
            {
                S3ObjectList list => list,
                S3Error => new S3ObjectList([], false),
            };
            foreach (var summary in page.Objects)
            {
                var removed = await s3.DeleteObjectAsync(summary.Key, cancellationToken);
                var deleteFailure = removed switch
                {
                    S3Deleted => (S3Error?)null,
                    S3Error deleteError => deleteError,
                };
                if (deleteFailure is { } failedDelete)
                {
                    return failedDelete;
                }
            }

            if (!page.IsTruncated || page.Objects.Count == 0)
            {
                return new S3Deleted(prefix);
            }
        }
    }

    public async ValueTask<BlobEvictionPassResult> EvictIdleAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled || !Directory.Exists(_root))
        {
            return new BlobEvictionPassResult(0, 0, 0);
        }

        var cutoff = timeProvider.GetUtcNow().UtcDateTime - config.BlobIdleAfter;
        var scanned = 0;
        var evicted = 0;
        long freed = 0;
        foreach (var path in EnumerateLocalFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (path.EndsWith(".tmp", StringComparison.Ordinal) || !TrySplitLocalPath(path, out var projectId, out var bucket, out var key))
            {
                continue;
            }

            scanned++;
            if (ReadFileStamp(path) is not { } before || before.LastUsedUtc > cutoff)
            {
                continue;
            }

            var head = await s3.HeadObjectAsync(ObjectKey(projectId, bucket, key), cancellationToken);
            var remoteSha = head switch
            {
                S3ObjectMeta meta when meta.SizeBytes == before.Length && meta.Metadata.TryGetValue(Sha256MetadataKey, out var sha) => sha,
                S3ObjectMeta => null,
                S3NotFound => null,
                S3Error => null,
            };
            if (remoteSha is null
                || !string.Equals(await HashLocalAsync(path, cancellationToken), remoteSha, StringComparison.OrdinalIgnoreCase)
                || ReadFileStamp(path) is not { } after
                || after != before)
            {
                continue;
            }

            S3Streams.DeleteQuietly(path);
            if (!File.Exists(path))
            {
                evicted++;
                freed += before.Length;
            }
        }

        return new BlobEvictionPassResult(scanned, evicted, freed);
    }

    public async ValueTask<PendingTaskPassResult> RetryPendingMirrorsAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled || !pending.IsReady)
        {
            return new PendingTaskPassResult(0, 0, 0);
        }

        var due = await pending.ListDueAsync(PendingS3TaskKind.MirrorBlob, PendingS3TaskStore.MaxBatch, cancellationToken);
        var tasks = due switch
        {
            IReadOnlyList<PendingS3Task> found => found,
            TierStorageFailure => [],
        };
        var completed = 0;
        var failed = 0;
        foreach (var task in tasks)
        {
            var parts = task.Target.Split('/', 3);
            if (parts.Length != 3 || !TryResolveLocalPath(parts[0], parts[1], parts[2], out var path) || ReadFileStamp(path) is null)
            {
                await pending.CompleteAsync(task, cancellationToken);
                completed++;
                continue;
            }

            var sha = await HashLocalAsync(path, cancellationToken);
            var mirrored = sha is null ? "local blob unreadable" : await MirrorAsync(parts[0], parts[1], parts[2], path, sha, cancellationToken);
            if (mirrored is { } reason)
            {
                await pending.RescheduleAsync(task, reason, cancellationToken);
                failed++;
            }
            else
            {
                await pending.CompleteAsync(task, cancellationToken);
                completed++;
            }
        }

        return new PendingTaskPassResult(tasks.Count, completed, failed);
    }

    private static string MirrorTarget(string projectId, string bucket, string key) => $"{projectId}/{bucket}/{NormalizeKey(key)}";

    private async ValueTask<string?> MirrorAsync(string projectId, string bucket, string key, string path, string sha256, CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { [Sha256MetadataKey] = sha256 };
        var uploaded = await s3.PutObjectAsync(ObjectKey(projectId, bucket, key), path, S3Streams.DefaultContentType, metadata, cancellationToken);
        return uploaded switch
        {
            S3ObjectPut => null,
            S3Error error => $"{error.Code} {error.Detail}",
        };
    }

    private static async ValueTask<string?> HashLocalAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await S3Streams.HashFileAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private IEnumerable<string> EnumerateLocalFiles()
    {
        IEnumerator<string> files;
        try
        {
            files = Directory.EnumerateFiles(_root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
            }).GetEnumerator();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        using (files)
        {
            while (true)
            {
                string current;
                try
                {
                    if (!files.MoveNext())
                    {
                        yield break;
                    }

                    current = files.Current;
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
                {
                    yield break;
                }

                yield return current;
            }
        }
    }

    private void OnPlatformEvent(PlatformEvent platformEvent)
    {
        var projectId = platformEvent switch
        {
            ProjectDeletedEvent project => project.ProjectId,
            Infrastructure.DatabaseDeletedEvent => null,
            FileUploadedEvent => null,
            FileDeletedEvent => null,
            BackupCompletedEvent => null,
            BackupFailedEvent => null,
            BackupRestoredEvent => null,
            BackupDeletedEvent => null,
            BillingUpdatedEvent => null,
        };
        if (projectId is null || !s3.IsEnabled || !config.BlobEnabled || S3KeyRules.ValidatePrefix($"blobs/{projectId}/") is not null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var queued = await pending.EnqueueAsync(PendingS3TaskKind.PurgePrefix, $"blobs/{projectId}/", $"project:{projectId}", CancellationToken.None);
            if (queued is TierStorageFailure failure)
            {
                LogMirrorFailed(logger, $"blobs/{projectId}/", failure.Message);
            }
        });
    }

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc, DateTime LastUsedUtc);

    private static FileStamp? ReadFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            var lastUsed = info.LastAccessTimeUtc > info.LastWriteTimeUtc ? info.LastAccessTimeUtc : info.LastWriteTimeUtc;
            return new FileStamp(info.Length, info.LastWriteTimeUtc, lastUsed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string NormalizeKey(string key) => key.Replace('\\', '/').TrimStart('/');

    private bool TryResolveLocalPath(string projectId, string bucket, string key, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(bucket) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var bucketRoot = Path.GetFullPath(Path.Combine(_root, projectId, bucket));
        if (!bucketRoot.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(bucketRoot, NormalizeKey(key)));
        if (!candidate.StartsWith(bucketRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || S3KeyRules.ValidateKey(ObjectKey(projectId, bucket, key)) is not null)
        {
            return false;
        }

        path = candidate;
        return true;
    }

    private bool TrySplitLocalPath(string path, out string projectId, out string bucket, out string key)
    {
        projectId = string.Empty;
        bucket = string.Empty;
        key = string.Empty;
        var relative = Path.GetRelativePath(_root, path).Replace('\\', '/');
        var parts = relative.Split('/', 3);
        if (parts.Length != 3 || parts[0] is ".." or "." || parts[2].Length == 0)
        {
            return false;
        }

        projectId = parts[0];
        bucket = parts[1];
        key = parts[2];
        return S3KeyRules.ValidateKey(ObjectKey(projectId, bucket, key)) is null;
    }

    private void Touch(string projectId, string bucket, string key)
    {
        if (!IsEnabled || !TryResolveLocalPath(projectId, bucket, key, out var path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.SetLastAccessTimeUtc(path, timeProvider.GetUtcNow().UtcDateTime);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogTouchFailed(logger, key, ex.Message);
        }
    }

    [LoggerMessage(EventId = 7430, Level = LogLevel.Warning, Message = "Mirroring blob {ObjectKey} to object storage failed: {Reason}")]
    private static partial void LogMirrorFailed(ILogger logger, string objectKey, string reason);

    [LoggerMessage(EventId = 7432, Level = LogLevel.Warning, Message = "Hydrated blob {Key} SHA-256 mismatch (expected {Expected}, received {Actual})")]
    private static partial void LogHydrateChecksumMismatch(ILogger logger, string key, string expected, string actual);

    [LoggerMessage(EventId = 7431, Level = LogLevel.Debug, Message = "Recording access time for blob {Key} failed: {Reason}")]
    private static partial void LogTouchFailed(ILogger logger, string key, string reason);
}
