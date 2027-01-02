using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files;

public sealed partial class FileObjectService
{
    public const long MaxWriteThroughCacheBytes = 1024L * 1024L;
    private static readonly TimeSpan DeleteCoalesceDelay = TimeSpan.FromMilliseconds(500);

    private int _deleteSignalPending;

    public void SetCachedBytesEstimate(long totalBytes) =>
        Interlocked.Exchange(ref _cachedBytesEstimate, Math.Max(0L, totalBytes));

    public void AdjustCachedBytesEstimate(long deltaBytes)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _cachedBytesEstimate);
            var updated = deltaBytes > 0 && current > long.MaxValue - deltaBytes
                ? long.MaxValue
                : Math.Max(0L, current + deltaBytes);
            if (Interlocked.CompareExchange(ref _cachedBytesEstimate, updated, current) == current)
            {
                return;
            }
        }
    }

    public void SignalDeleteJobs()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!IsRemoteEnabled)
        {
            SignalJobs();
            return;
        }

        if (Interlocked.CompareExchange(ref _deleteSignalPending, 1, 0) != 0)
        {
            return;
        }

        _ = DelayAndSignalDeleteJobsAsync();
    }

    public void DeleteLocalCacheFile(string localPath)
    {
        if (string.IsNullOrEmpty(localPath))
        {
            return;
        }

        try
        {
            if (File.Exists(localPath))
            {
                File.Delete(localPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLocalCacheDeleteFailed(_logger, localPath, ex.Message);
        }
    }

    private void OnLocalCacheBlobRemoved(string localPath, long sizeBytes)
    {
        DeleteLocalCacheFile(localPath);
        AdjustCachedBytesEstimate(-sizeBytes);
    }

    private async Task DelayAndSignalDeleteJobsAsync()
    {
        try
        {
            await Task.Delay(DeleteCoalesceDelay, _timeProvider).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
        finally
        {
            Volatile.Write(ref _deleteSignalPending, 0);
        }

        SignalJobs();
    }

    private bool ShouldWriteThroughCache(long? declaredLength, long writeThroughCap)
    {
        if (!IsRemoteEnabled || MaxCacheBytes <= 0 || writeThroughCap <= 0)
        {
            return false;
        }

        var remaining = MaxCacheBytes - Interlocked.Read(ref _cachedBytesEstimate);
        if (remaining <= 0)
        {
            return false;
        }

        if (declaredLength is { } length)
        {
            return length > 0 && length <= writeThroughCap && length <= remaining;
        }

        return true;
    }

    private async ValueTask<FileUploadOutcome> UploadSmallWithDedupAsync(
        string projectId,
        FileBucketRecord bucket,
        string key,
        Stream body,
        string contentType,
        long maxBytes,
        ObjectWriteConditions conditions,
        long replacementBytes,
        CancellationToken cancellationToken)
    {
        var bufferLimit = (int)Math.Min(MaxWriteThroughCacheBytes, maxBytes);
        var rented = ArrayPool<byte>.Shared.Rent(bufferLimit + 1);
        try
        {
            var totalRead = 0;
            while (totalRead <= bufferLimit)
            {
                var read = await body.ReadAsync(rented.AsMemory(totalRead, bufferLimit + 1 - totalRead), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead > maxBytes)
            {
                return new FileBlobTooLarge(maxBytes);
            }

            if (totalRead > MaxWriteThroughCacheBytes)
            {
                var prefix = rented.AsSpan(0, totalRead).ToArray();
                await using var combined = new PrependedStream(prefix, body, leaveOpen: true);
                return await UploadStreamingCoreAsync(
                    projectId,
                    bucket,
                    key,
                    combined,
                    contentType,
                    declaredLength: null,
                    maxBytes,
                    conditions,
                    replacementBytes,
                    cancellationToken);
            }

            var payload = rented.AsMemory(0, totalRead);
            var shaBytes = new byte[SHA256.HashSizeInBytes];
            SHA256.HashData(payload.Span, shaBytes);
            var shaHex = Convert.ToHexStringLower(shaBytes);
            var etag = $"\"{shaHex}\"";
            var dedupeInput = new CommitObjectInput(
                projectId,
                bucket.Id,
                bucket.Name,
                key,
                string.Empty,
                string.Empty,
                contentType,
                totalRead,
                shaBytes,
                shaHex,
                etag,
                Crc32C: null,
                IsRemoteEnabled,
                conditions,
                MinimumReplacedBytes: Math.Min(replacementBytes, totalRead));

            var deduped = await _catalog.CommitDeduplicatedObjectAsync(dedupeInput, CancellationToken.None);
            switch (deduped)
            {
                case CommitObjectResult res:
                    await WriteThroughCacheBytesAsync(res.Object, payload, deduplicated: true);
                    if (res.ReplacedStorageKey is not null)
                    {
                        SignalDeleteJobs();
                    }

                    return res.Object;
                case FileCatalogDedupeMiss:
                    break;
                case FileCatalogConflict conflict:
                    return conflict;
                case FileCatalogPreconditionFailed:
                    return new FileBlobPreconditionFailed(key);
                case FileCatalogNotFound nf:
                    return new FileBlobNotFound(nf.Message);
                case FileCatalogStorageError err:
                    FileLog.MetadataCommitFailed(_logger, bucket.Name, key, err.Message);
                    return new FileBlobIoFailure(err.Message);
            }

            var blobId = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
            var storageKey = $"blobs/{projectId}/{blobId}";
            var putOptions = new ObjectPutOptions(
                contentType,
                totalRead,
                maxBytes,
                Metadata: null,
                ComputeCrc32C: IsRemoteEnabled,
                SkipSidecar: true,
                Upload: ObjectUploadClass.Customer);

            ObjectPutOutcome uploaded;
            try
            {
                uploaded = await _blobClient.PutBytesAsync(storageKey, payload, putOptions, cancellationToken);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await CleanupOrphanedBlobAsync(storageKey, blobId);
                throw;
            }

            return uploaded switch
            {
                ObjectPutResult put => await CommitUploadedBlobAsync(
                    projectId,
                    bucket,
                    key,
                    blobId,
                    storageKey,
                    contentType,
                    put,
                    conditions,
                    replacementBytes,
                    capture: null,
                    bufferedBytes: payload),
                StorageError { Code: StorageError.TooLargeCode } => new FileBlobTooLarge(maxBytes),
                StorageError { Code: StorageError.InvalidKeyCode } err => new FileBlobInvalidKey(err.Detail),
                StorageError err => LogAndFailWrite(bucket.Name, key, $"{err.Code}: {err.Detail}"),
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private ValueTask WriteThroughCacheIfCapturedAsync(
        FileObjectRecord obj,
        UploadCacheCaptureStream? capture,
        bool deduplicated)
    {
        if (capture is null
            || capture.Overflowed
            || obj.SizeBytes <= 0
            || capture.CapturedLength != obj.SizeBytes
            || !capture.TryGetWrittenMemory(out var data))
        {
            return ValueTask.CompletedTask;
        }

        return WriteThroughCacheBytesAsync(obj, data, deduplicated);
    }

    private async ValueTask WriteThroughCacheBytesAsync(
        FileObjectRecord obj,
        ReadOnlyMemory<byte> data,
        bool deduplicated)
    {
        var writeThroughCap = Math.Min(MaxCachedBlobBytes, MaxWriteThroughCacheBytes);
        if (!IsRemoteEnabled
            || MaxCacheBytes <= 0
            || obj.SizeBytes <= 0
            || obj.SizeBytes > writeThroughCap
            || data.Length != obj.SizeBytes
            || obj.SizeBytes > MaxCacheBytes - Interlocked.Read(ref _cachedBytesEstimate))
        {
            return;
        }

        if (deduplicated)
        {
            var existingCache = await _catalog.TryGetCachedBlobAsync(obj.BlobId, CancellationToken.None).ConfigureAwait(false);
            var alreadyCached = existingCache switch
            {
                LocalCacheRecord => true,
                FileCatalogNotFound => false,
                FileCatalogStorageError => true,
            };
            if (alreadyCached)
            {
                return;
            }
        }

        var shard = obj.BlobId.Length >= 2 ? obj.BlobId[^2..] : "00";
        var finalPath = Path.Combine(_cacheDirectory, shard, obj.BlobId);
        var tempPath = Path.Combine(_cacheDirectory, CacheTeeStream.TempDirectoryName, $"{obj.BlobId}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tempPath) ?? ".");
            await using (var file = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous))
            {
                await file.WriteAsync(data, CancellationToken.None).ConfigureAwait(false);
                await file.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(finalPath) ?? ".");
            File.Move(tempPath, finalPath, overwrite: true);
            var recorded = await _catalog.RecordCachedBlobAsync(
                obj.BlobId,
                obj.StorageKey,
                finalPath,
                obj.SizeBytes,
                CancellationToken.None).ConfigureAwait(false);
            var ok = recorded switch
            {
                bool value => value,
                FileCatalogStorageError => false,
            };
            if (ok)
            {
                AdjustCachedBytesEstimate(obj.SizeBytes);
                return;
            }

            StorageStreams.DeleteQuietly(finalPath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StorageStreams.DeleteQuietly(tempPath);
            StorageStreams.DeleteQuietly(finalPath);
        }
    }

    private async ValueTask<FileStreamReadOutcome?> TryOpenCachedAsync(
        FileObjectRecord obj,
        ByteRange? range,
        CancellationToken cancellationToken)
    {
        var cachedOutcome = await _catalog.TryGetCachedBlobAsync(obj.BlobId, cancellationToken);
        var cached = cachedOutcome switch
        {
            LocalCacheRecord rec => rec,
            FileCatalogNotFound => null,
            FileCatalogStorageError => null,
        };
        if (cached is null)
        {
            return null;
        }

        try
        {
            var info = new FileInfo(cached.LocalPath);
            if (!info.Exists)
            {
                return null;
            }

            if (info.Length != obj.SizeBytes)
            {
                DeleteLocalCacheFile(cached.LocalPath);
                _ = await _catalog.RemoveCachedBlobAsync(obj.BlobId, CancellationToken.None);
                AdjustCachedBytesEstimate(-cached.SizeBytes);
                return null;
            }

            if (range is { } requested && !requested.IsValid)
            {
                return new FileBlobInvalidKey("Byte range is invalid.");
            }

            _catalog.TouchCachedBlob(obj.BlobId);
            return BuildLocalFileDownload(cached.LocalPath, info.Length, range);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void SweepUnfinishedCacheFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.tmp"))
        {
            StorageStreams.DeleteQuietly(path);
        }
    }

    private static long ParseMaxCacheBytes() =>
        long.TryParse(
            Environment.GetEnvironmentVariable("TS_FILES_CACHE_MAX_BYTES"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? Math.Max(0L, parsed)
            : DefaultMaxCacheBytes;
}
