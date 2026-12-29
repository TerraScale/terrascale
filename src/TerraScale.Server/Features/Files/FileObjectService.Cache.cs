using System.Globalization;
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

    private async ValueTask WriteThroughCacheIfCapturedAsync(
        FileObjectRecord obj,
        UploadCacheCaptureStream? capture)
    {
        if (capture is null
            || capture.Overflowed
            || obj.SizeBytes <= 0
            || capture.CapturedLength != obj.SizeBytes
            || !capture.TryGetWrittenMemory(out var data)
            || data.Length != obj.SizeBytes
            || obj.SizeBytes > MaxCacheBytes - Interlocked.Read(ref _cachedBytesEstimate))
        {
            return;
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
                file.Flush(flushToDisk: true);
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
