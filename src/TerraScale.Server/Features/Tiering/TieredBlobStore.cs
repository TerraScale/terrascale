using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public sealed record BlobEvictionPassResult(int Scanned, int Evicted, long BytesFreed);

public readonly record struct BlobHydrated(string Key, long SizeBytes);

public readonly union BlobHydrateOutcome(BlobHydrated, BlobNotFound, BlobInvalidKey, BlobIoFailure);

public sealed partial class TieredBlobStore(
    FileBlobStore local,
    S3ObjectClient s3,
    TieredStorageConfig config,
    ServerConfig serverConfig,
    TimeProvider timeProvider,
    ILogger<TieredBlobStore> logger)
{
    private const int DeleteListBatch = 1000;

    private readonly string _root = Path.GetFullPath(Path.Combine(serverConfig.DataDirectory, "files"));

    public bool IsEnabled => config.BlobEnabled && s3.IsEnabled;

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
        var stored = written switch
        {
            BlobWritten => true,
            BlobInvalidKey => false,
            BlobIoFailure => false,
        };
        if (IsEnabled && stored && TryResolveLocalPath(projectId, bucket, key, out var path))
        {
            var remoteKey = ObjectKey(projectId, bucket, key);
            var uploaded = await s3.PutObjectAsync(remoteKey, path, S3Streams.DefaultContentType, null, cancellationToken);
            var mirrorFailure = uploaded switch
            {
                S3ObjectPut => null,
                S3Error error => $"{error.Code} {error.Detail}",
            };
            if (mirrorFailure is { } reason)
            {
                LogMirrorFailed(logger, remoteKey, reason);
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

        var downloaded = await s3.GetObjectToFileAsync(ObjectKey(projectId, bucket, key), path, config.MaxSnapshotBytes, cancellationToken);
        return downloaded switch
        {
            S3ObjectDownloaded file => new BlobHydrated(key, file.SizeBytes),
            S3NotFound => new BlobNotFound(key),
            S3Error { Code: S3Error.InvalidKeyCode } error => new BlobInvalidKey(error.Detail),
            S3Error error => new BlobIoFailure($"Hydrating blob from object storage failed: {error.Code} {error.Detail}"),
        };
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
        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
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
            var mirrored = head switch
            {
                S3ObjectMeta meta => meta.SizeBytes == before.Length,
                S3NotFound => false,
                S3Error => false,
            };
            if (!mirrored || ReadFileStamp(path) is not { } after || after != before)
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

    [LoggerMessage(EventId = 7431, Level = LogLevel.Debug, Message = "Recording access time for blob {Key} failed: {Reason}")]
    private static partial void LogTouchFailed(ILogger logger, string key, string reason);
}
