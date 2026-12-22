using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Tiering;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files;

public sealed class OpenedFileBlob(Stream content, long length, byte[] head, IAsyncDisposable? owner) : IAsyncDisposable
{
    public Stream Content => content;

    public long Length => length;

    public byte[] Head => head;

    public async ValueTask DisposeAsync()
    {
        await content.DisposeAsync();
        if (owner is not null)
        {
            await owner.DisposeAsync();
        }
    }
}

[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Domain handle wrapping a streaming download response and its lifetime.")]
public sealed class FileDownloadStream : IAsyncDisposable
{
    private readonly IAsyncDisposable? _owner;
    private Stream? _content;

    public FileDownloadStream(
        Stream content,
        long contentLength,
        long totalLength,
        ContentRangeInfo? contentRange,
        bool isPartial,
        bool isSeekableLocal,
        IAsyncDisposable? owner)
    {
        _content = content ?? throw new ArgumentNullException(nameof(content));
        ContentLength = contentLength;
        TotalLength = totalLength;
        ContentRange = contentRange;
        IsPartial = isPartial;
        IsSeekableLocal = isSeekableLocal;
        _owner = owner;
    }

    private FileDownloadStream(
        string localFilePath,
        long offset,
        long contentLength,
        long totalLength,
        ContentRangeInfo? contentRange,
        bool isPartial)
    {
        LocalFilePath = localFilePath;
        Offset = offset;
        ContentLength = contentLength;
        TotalLength = totalLength;
        ContentRange = contentRange;
        IsPartial = isPartial;
        IsSeekableLocal = true;
    }

    public static FileDownloadStream ForLocalFile(
        string localFilePath,
        long offset,
        long contentLength,
        long totalLength,
        ContentRangeInfo? contentRange,
        bool isPartial) =>
        new(localFilePath, offset, contentLength, totalLength, contentRange, isPartial);

    public Stream Content => _content ??= OpenLocalStream();

    public string? LocalFilePath { get; }

    public long Offset { get; }

    public long ContentLength { get; }

    public long TotalLength { get; }

    public ContentRangeInfo? ContentRange { get; }

    public bool IsPartial { get; }

    public bool IsSeekableLocal { get; }

    public async ValueTask DisposeAsync()
    {
        if (_content is not null)
        {
            await _content.DisposeAsync();
        }

        if (_owner is not null)
        {
            await _owner.DisposeAsync();
        }
    }

    private FileStream OpenLocalStream()
    {
        var stream = new FileStream(
            LocalFilePath!,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            StorageStreams.BufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (Offset > 0)
        {
            stream.Seek(Offset, SeekOrigin.Begin);
        }

        return stream;
    }
}

public readonly record struct FileBlobNotFound(string Key);

public readonly record struct FileBlobInvalidKey(string Message);

public readonly record struct FileBlobTooLarge(long MaxBytes);

public readonly record struct FileBlobPreconditionFailed(string Key);

public readonly record struct FileBlobRangeNotSatisfiable(long TotalLength);

public readonly record struct FileBlobIoFailure(string Message);

public readonly union FileUploadOutcome(
    FileObjectRecord,
    FileBlobTooLarge,
    FileCatalogConflict,
    FileBlobPreconditionFailed,
    FileBlobInvalidKey,
    FileBlobNotFound,
    FileBlobIoFailure);

public readonly union FileStreamReadOutcome(
    FileDownloadStream,
    FileBlobNotFound,
    FileBlobRangeNotSatisfiable,
    FileBlobInvalidKey,
    FileBlobIoFailure);

public readonly union FileHeadReadOutcome(
    OpenedFileBlob,
    FileBlobNotFound,
    FileBlobInvalidKey,
    FileBlobIoFailure);

public readonly union FileStoreWriteOutcome(
    ObjectPutResult,
    FileBlobInvalidKey,
    FileBlobIoFailure);

public sealed partial class FileObjectService : IDisposable
{
    public const long MaxCachedBlobBytes = 16L * 1024 * 1024;
    public const long DefaultMaxCacheBytes = 1024L * 1024 * 1024;

    private readonly FileCatalogStore _catalog;
    private readonly ObjectStoreClient _blobClient;
    private readonly bool _ownsBlobClient;
    private readonly string? _localBucketRoot;
    private readonly string _cacheDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FileObjectService> _logger;
    private readonly SemaphoreSlim _jobSignal = new(0, 1);
    private long _cachedBytesEstimate;
    private int _disposed;

    public FileObjectService(
        FileCatalogStore catalog,
        ObjectStoreClient sharedClient,
        ServerConfig serverConfig,
        TieredStorageConfig tiering,
        TimeProvider timeProvider,
        ILogger<FileObjectService> logger)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sharedClient);
        ArgumentNullException.ThrowIfNull(serverConfig);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _catalog = catalog;
        _timeProvider = timeProvider;
        _logger = logger;
        _cacheDirectory = Path.GetFullPath(Path.Combine(serverConfig.DataDirectory, "files-cache"));
        SweepUnfinishedCacheFiles(Path.Combine(_cacheDirectory, CacheTeeStream.TempDirectoryName));
        MaxCacheBytes = tiering.BlobEnabled ? ParseMaxCacheBytes() : 0;

        if (sharedClient.IsEnabled)
        {
            _blobClient = sharedClient;
            _ownsBlobClient = false;
            IsRemoteEnabled = sharedClient.Mode == StorageBackendMode.RemoteS3;
        }
        else
        {
            var localConfig = StorageConfig.Disabled with
            {
                Mode = StorageBackendMode.LocalDisk,
                Bucket = "blobs",
                LocalDirectory = Path.GetFullPath(Path.Combine(serverConfig.DataDirectory, "files")),
            };
            _blobClient = new ObjectStoreClient(localConfig, timeProvider);
            _ownsBlobClient = true;
            IsRemoteEnabled = false;
        }

        _localBucketRoot = _blobClient.Mode == StorageBackendMode.LocalDisk
            ? Path.Combine(Path.GetFullPath(_blobClient.Config.LocalDirectory), _blobClient.Config.Bucket)
            : null;

        catalog.SetJobSignal(SignalJobs);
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

    public ObjectStoreClient BlobClient => _blobClient;

    public bool IsRemoteEnabled { get; }

    public long MaxCacheBytes { get; }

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

    public void SignalJobs()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (_jobSignal.CurrentCount == 0)
            {
                _jobSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask WaitForJobSignalAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _ = await _jobSignal.WaitAsync(interval, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask<FileUploadOutcome> UploadStreamAsync(
        string projectId,
        FileBucketRecord bucket,
        string key,
        Stream body,
        string contentType,
        long? declaredLength,
        long maxBytes,
        ObjectWriteConditions conditions,
        long replacementBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentNullException.ThrowIfNull(body);

        var blobId = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
        var storageKey = $"blobs/{projectId}/{blobId}";
        var putOptions = new ObjectPutOptions(
            contentType,
            declaredLength,
            maxBytes,
            Metadata: null,
            ComputeCrc32C: IsRemoteEnabled,
            SkipSidecar: true,
            Upload: ObjectUploadClass.Customer);

        ObjectPutOutcome uploaded;
        try
        {
            uploaded = await _blobClient.PutStreamAsync(storageKey, body, putOptions, cancellationToken);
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
                replacementBytes),
            StorageError { Code: StorageError.TooLargeCode } => new FileBlobTooLarge(maxBytes),
            StorageError { Code: StorageError.InvalidKeyCode } err => new FileBlobInvalidKey(err.Detail),
            StorageError err => LogAndFailWrite(bucket.Name, key, $"{err.Code}: {err.Detail}"),
        };
    }

    public async ValueTask<FileStreamReadOutcome> OpenReadStreamAsync(
        FileObjectRecord obj,
        ByteRange? range,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(obj);

        if (IsRemoteEnabled && MaxCacheBytes > 0)
        {
            var cachedOutcome = await TryOpenCachedAsync(obj, range, cancellationToken);
            if (cachedOutcome is { } cachedResult)
            {
                return cachedResult;
            }
        }
        else if (_localBucketRoot is { } localRoot)
        {
            return OpenLocalDiskFile(localRoot, obj, range);
        }

        var opened = await _blobClient.OpenReadAsync(obj.StorageKey, new ObjectGetOptions(Range: range, SkipSidecar: true), cancellationToken);
        return opened switch
        {
            ObjectStreamReader reader => BuildDownloadStream(obj, range, reader),
            ObjectNotFound => new FileBlobNotFound(obj.Key),
            ObjectRangeNotSatisfiable when range is { } requested && requested.Start >= obj.SizeBytes =>
                new FileBlobRangeNotSatisfiable(obj.SizeBytes),
            ObjectRangeNotSatisfiable => new FileBlobIoFailure("Storage rejected a range valid in the catalog."),
            ObjectNotModified => new FileBlobIoFailure("Unexpected not-modified response from storage backend."),
            ObjectPreconditionFailed => new FileBlobIoFailure("Unexpected precondition-failed response from storage backend."),
            StorageError { Code: StorageError.InvalidKeyCode } err => new FileBlobInvalidKey(err.Detail),
            StorageError err => new FileBlobIoFailure($"{err.Code}: {err.Detail}"),
        };
    }

    public async ValueTask<FileHeadReadOutcome> OpenReadWithHeadAsync(
        string projectId,
        string bucketName,
        string key,
        int headLength,
        CancellationToken cancellationToken)
    {
        var lookedUp = await _catalog.GetObjectByNameAsync(projectId, bucketName, key, cancellationToken);
        return lookedUp switch
        {
            FileObjectRecord obj => await ReadHeadFromObjectAsync(obj, headLength, cancellationToken),
            FileCatalogNotFound => new FileBlobNotFound(key),
            FileCatalogStorageError err => new FileBlobIoFailure(err.Message),
        };
    }

    public string? RefuseReplicatedBlob(long sizeBytes) => _blobClient.RefuseBackgroundUpload(sizeBytes)?.Detail;

    public async ValueTask<FileStoreWriteOutcome> StoreReplicatedBlobAsync(
        string storageKey,
        Stream content,
        string contentType,
        long? contentLength,
        string? expectedSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var options = new ObjectPutOptions(
            contentType,
            contentLength,
            long.MaxValue,
            ExpectedSha256: expectedSha256,
            SkipSidecar: true);
        var put = await _blobClient.PutStreamAsync(storageKey, content, options, cancellationToken);
        return put switch
        {
            ObjectPutResult ok => ok,
            StorageError { Code: StorageError.InvalidKeyCode } err => new FileBlobInvalidKey(err.Detail),
            StorageError err => new FileBlobIoFailure($"{err.Code}: {err.Detail}"),
        };
    }

    public async ValueTask<bool> BlobExistsLocallyOrRemotelyAsync(string storageKey, CancellationToken cancellationToken)
    {
        var head = await _blobClient.HeadAsync(storageKey, cancellationToken);
        return head switch
        {
            ObjectHead => true,
            ObjectNotFound => false,
            StorageError => false,
        };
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsBlobClient)
        {
            _blobClient.Dispose();
        }

        _jobSignal.Dispose();
    }

    private async ValueTask<FileUploadOutcome> CommitUploadedBlobAsync(
        string projectId,
        FileBucketRecord bucket,
        string key,
        string blobId,
        string storageKey,
        string contentType,
        ObjectPutResult put,
        ObjectWriteConditions conditions,
        long replacementBytes)
    {
        var shaBytes = Convert.FromHexString(put.Sha256);
        var etag = $"\"{put.Sha256}\"";
        var input = new CommitObjectInput(
            projectId,
            bucket.Id,
            bucket.Name,
            key,
            blobId,
            storageKey,
            contentType,
            put.SizeBytes,
            shaBytes,
            put.Sha256,
            etag,
            put.Crc32C,
            IsRemoteEnabled,
            conditions,
            MinimumReplacedBytes: Math.Min(replacementBytes, put.SizeBytes));

        var committed = await _catalog.CommitObjectAsync(input, isFreshBlob: true, CancellationToken.None);
        return committed switch
        {
            CommitObjectResult res => FinishCommit(res),
            FileCatalogConflict conflict => await CleanupAndReturnAsync(storageKey, blobId, conflict),
            FileCatalogPreconditionFailed => await CleanupAndReturnAsync(storageKey, blobId, new FileBlobPreconditionFailed(key)),
            FileCatalogNotFound nf => await CleanupAndReturnAsync(storageKey, blobId, new FileBlobNotFound(nf.Message)),
            FileCatalogStorageError err => await CleanupAndFailCommitAsync(bucket.Name, key, storageKey, blobId, err.Message),
        };
    }

    private FileUploadOutcome FinishCommit(CommitObjectResult committed)
    {
        if (committed.ReplacedStorageKey is not null)
        {
            SignalJobs();
        }

        return committed.Object;
    }

    private async ValueTask<FileUploadOutcome> CleanupAndReturnAsync(
        string storageKey,
        string blobId,
        FileUploadOutcome outcome)
    {
        await CleanupOrphanedBlobAsync(storageKey, blobId);
        return outcome;
    }

    private async ValueTask<FileUploadOutcome> CleanupAndFailCommitAsync(
        string bucketName,
        string key,
        string storageKey,
        string blobId,
        string reason)
    {
        FileLog.MetadataCommitFailed(_logger, bucketName, key, reason);
        await CleanupOrphanedBlobAsync(storageKey, blobId);
        return new FileBlobIoFailure(reason);
    }

    private async ValueTask CleanupOrphanedBlobAsync(string storageKey, string blobId)
    {
        var deleted = await _blobClient.DeleteAsync(storageKey, CancellationToken.None);
        var failure = deleted switch
        {
            ObjectDeleted => null,
            StorageError err => $"{err.Code}: {err.Detail}",
        };
        if (failure is null)
        {
            return;
        }

        LogOrphanDeleteDeferred(_logger, storageKey, failure);
        _ = await _catalog.EnqueueJobAsync(StorageJobKind.DeleteBlob, storageKey, blobId, CancellationToken.None);
        SignalJobs();
    }

    private FileUploadOutcome LogAndFailWrite(string bucketName, string key, string reason)
    {
        FileLog.BlobWriteFailed(_logger, bucketName, key, reason);
        return new FileBlobIoFailure(reason);
    }

    private FileStreamReadOutcome OpenLocalDiskFile(string bucketRoot, FileObjectRecord obj, ByteRange? range)
    {
        if (StorageKeyRules.ValidateKey(obj.StorageKey) is { } keyReason)
        {
            return new FileBlobInvalidKey(keyReason);
        }

        var objectKey = _blobClient.Config.ToObjectKey(obj.StorageKey);
        if (StorageKeyRules.ValidateKey(objectKey) is { } fullReason)
        {
            return new FileBlobInvalidKey(fullReason);
        }

        var fullPath = Path.GetFullPath(Path.Combine(bucketRoot, objectKey));
        if (!fullPath.StartsWith(bucketRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return new FileBlobInvalidKey($"Object key escapes bucket '{_blobClient.Config.Bucket}'.");
        }

        if (range is { } requested && !requested.IsValid)
        {
            return new FileBlobInvalidKey("Byte range is invalid.");
        }

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return new FileBlobNotFound(obj.Key);
            }

            if (info.Length != obj.SizeBytes)
            {
                return new FileBlobIoFailure("Stored object length differs from the catalog.");
            }

            return BuildLocalFileDownload(fullPath, info.Length, range);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new FileBlobNotFound(obj.Key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileBlobIoFailure(ex.Message);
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

    private static FileStreamReadOutcome BuildLocalFileDownload(string localPath, long totalLength, ByteRange? range)
    {
        if (range is { } r)
        {
            if (totalLength == 0 || r.Start >= totalLength)
            {
                return new FileBlobRangeNotSatisfiable(totalLength);
            }

            var start = r.Start;
            var end = r.End is { } requestedEnd ? Math.Min(requestedEnd, totalLength - 1) : totalLength - 1;
            var length = (end - start) + 1;
            var contentRange = new ContentRangeInfo(start, end, totalLength);
            return FileDownloadStream.ForLocalFile(localPath, start, length, totalLength, contentRange, isPartial: true);
        }

        return FileDownloadStream.ForLocalFile(localPath, 0, totalLength, totalLength, null, isPartial: false);
    }

    private FileStreamReadOutcome BuildDownloadStream(FileObjectRecord obj, ByteRange? range, ObjectStreamReader reader)
    {
        var storedLength = reader.Head.ContentRange?.TotalLength ?? reader.Head.SizeBytes;
        if (storedLength != obj.SizeBytes)
        {
            reader.Dispose();
            return new FileBlobIoFailure("Stored object length differs from the catalog.");
        }

        Stream stream = reader.Content;
        if (IsRemoteEnabled
            && range is null
            && obj.SizeBytes > 0
            && obj.SizeBytes <= MaxCachedBlobBytes
            && MaxCacheBytes > 0
            && obj.SizeBytes <= MaxCacheBytes - Interlocked.Read(ref _cachedBytesEstimate))
        {
            stream = new CacheTeeStream(
                reader.Content,
                _catalog,
                _cacheDirectory,
                obj.BlobId,
                obj.StorageKey,
                obj.SizeBytes,
                obj.Sha256,
                _timeProvider,
                AdjustCachedBytesEstimate);
        }

        if (range is not null && reader.Head.ContentRange is { } cr)
        {
            return new FileDownloadStream(stream, reader.Head.SizeBytes, cr.TotalLength, cr, isPartial: true, isSeekableLocal: false, owner: reader);
        }

        return new FileDownloadStream(stream, reader.Head.SizeBytes, obj.SizeBytes, null, isPartial: false, isSeekableLocal: false, owner: reader);
    }

    private async ValueTask<FileHeadReadOutcome> ReadHeadFromObjectAsync(
        FileObjectRecord obj,
        int headLength,
        CancellationToken cancellationToken)
    {
        var opened = await OpenReadStreamAsync(obj, null, cancellationToken);
        return opened switch
        {
            FileDownloadStream download => await ReadHeadBytesAsync(obj, download, headLength, cancellationToken),
            FileBlobNotFound nf => nf,
            FileBlobRangeNotSatisfiable => new FileBlobIoFailure("Unexpected range error while reading object head."),
            FileBlobInvalidKey invalid => invalid,
            FileBlobIoFailure io => io,
        };
    }

    private static async ValueTask<FileHeadReadOutcome> ReadHeadBytesAsync(
        FileObjectRecord obj,
        FileDownloadStream download,
        int headLength,
        CancellationToken cancellationToken)
    {
        var target = (int)Math.Min(Math.Max(0, headLength), Math.Min(obj.SizeBytes, Array.MaxLength));
        try
        {
            var head = target == 0 ? [] : new byte[target];
            var totalRead = 0;
            while (totalRead < target)
            {
                var read = await download.Content.ReadAsync(head.AsMemory(totalRead, target - totalRead), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead != head.Length)
            {
                head = head[..totalRead];
            }

            var prepended = new PrependedStream(head, download.Content, leaveOpen: true);
            return new OpenedFileBlob(prepended, obj.SizeBytes, head, download);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            await download.DisposeAsync();
            return new FileBlobIoFailure(ex.Message);
        }
        catch
        {
            await download.DisposeAsync();
            throw;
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

    [LoggerMessage(EventId = 4161, Level = LogLevel.Warning, Message = "Deferred orphaned blob deletion for {StorageKey} to background queue: {Reason}")]
    private static partial void LogOrphanDeleteDeferred(ILogger logger, string storageKey, string reason);

    [LoggerMessage(EventId = 4162, Level = LogLevel.Warning, Message = "Failed to delete local cache file {Path}: {Reason}")]
    private static partial void LogLocalCacheDeleteFailed(ILogger logger, string path, string reason);
}
