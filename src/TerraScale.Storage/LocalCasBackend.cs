using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;

namespace TerraScale.Storage;

public sealed partial class LocalCasBackend
{
    private const string StagingDirectoryName = ".staging";

    private const string MetaDirectoryName = ".meta";

    private const string MultipartDirectoryName = ".multipart";

    private const string LegacySidecarSuffix = ".meta.json";

    private readonly string _root;
    private readonly string _bucketRoot;
    private readonly string _metaRoot;
    private readonly string _stagingRoot;
    private readonly string _multipartRoot;
    private readonly string _bucket;
    private readonly TimeProvider _timeProvider;

    public LocalCasBackend(string localDirectory, string bucket, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(localDirectory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!StorageKeyRules.IsValidBucketName(bucket))
        {
            throw new ArgumentException($"Bucket '{bucket}' is not a valid bucket name.", nameof(bucket));
        }

        _root = Path.GetFullPath(localDirectory);
        _bucket = bucket;
        _bucketRoot = Path.Combine(_root, bucket);
        _metaRoot = Path.Combine(_root, MetaDirectoryName, bucket);
        _stagingRoot = Path.Combine(_root, StagingDirectoryName);
        _multipartRoot = Path.Combine(_root, MultipartDirectoryName, bucket);
        _timeProvider = timeProvider;
    }

    public string BucketRoot => _bucketRoot;

    public async ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        string objectKey,
        Stream content,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason))
        {
            return StorageError.InvalidKey(reason);
        }

        if (options.ContentLength is { } declared && declared > options.MaxBytes)
        {
            return StorageError.TooLarge(options.MaxBytes);
        }

        var stagingPath = NewStagingPath();
        var metaStagingPath = NewStagingPath();
        var rented = ArrayPool<byte>.Shared.Rent(StorageStreams.BufferBytes);
        try
        {
            Directory.CreateDirectory(_stagingRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _bucketRoot);

            long size = 0;
            uint crc32C = 0;
            string sha;
            await using (var output = new FileStream(
                stagingPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StorageStreams.BufferBytes,
                useAsync: true))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                int read;
                while ((read = await content.ReadAsync(rented.AsMemory(0, StorageStreams.BufferBytes), cancellationToken)
                    .ConfigureAwait(false)) > 0)
                {
                    if (read > options.MaxBytes - size)
                    {
                        return StorageError.TooLarge(options.MaxBytes);
                    }

                    hash.AppendData(rented, 0, read);
                    if (options.ComputeCrc32C)
                    {
                        crc32C = Crc32C.Append(crc32C, rented.AsSpan(0, read));
                    }

                    await output.WriteAsync(rented.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    size += read;
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                sha = Convert.ToHexStringLower(hash.GetCurrentHash());
            }

            if (!string.IsNullOrEmpty(options.ExpectedSha256)
                && !string.Equals(sha, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return StorageError.ChecksumMismatch(options.ExpectedSha256, sha);
            }

            var contentType = string.IsNullOrWhiteSpace(options.ContentType) ? StorageStreams.DefaultContentType : options.ContentType;
            uint? finalCrc = options.ComputeCrc32C ? crc32C : null;
            var meta = new LocalSidecar(
                contentType,
                size,
                sha,
                finalCrc,
                _timeProvider.GetUtcNow(),
                options.Metadata is null ? [] : new Dictionary<string, string>(options.Metadata, StringComparer.Ordinal));

            Directory.CreateDirectory(Path.GetDirectoryName(metaPath) ?? _metaRoot);
            await WriteSidecarAsync(metaStagingPath, meta, cancellationToken).ConfigureAwait(false);
            StorageStreams.DeleteQuietly(metaPath);
            StorageStreams.DeleteQuietly(path + LegacySidecarSuffix);
            File.Move(stagingPath, path, overwrite: true);
            File.Move(metaStagingPath, metaPath, overwrite: true);
            return new ObjectPutResult(key, size, QuoteETag(sha), sha, finalCrc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            StorageStreams.DeleteQuietly(stagingPath);
            StorageStreams.DeleteQuietly(metaStagingPath);
        }
    }

    public async ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string objectKey,
        string filePath,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StorageStreams.BufferBytes,
                useAsync: true);
            return await PutStreamAsync(key, objectKey, stream, options with { ContentLength = stream.Length }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
    }

    public async ValueTask<ObjectPutOutcome> PutBytesAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var stream = new MemoryStream(payload.ToArray(), writable: false);
        return await PutStreamAsync(key, objectKey, stream, options with { ContentLength = payload.Length }, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        string objectKey,
        ObjectGetOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason))
        {
            return StorageError.InvalidKey(reason);
        }

        if (options.Range is { } requested && !requested.IsValid)
        {
            return StorageError.InvalidKey("Byte range is invalid.");
        }

        if (!File.Exists(path))
        {
            return new ObjectNotFound(key);
        }

        FileStream? fileStream = null;
        var transferred = false;
        try
        {
            fileStream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StorageStreams.BufferBytes,
                useAsync: true);
            var totalLength = fileStream.Length;
            var sidecar = await ReadSidecarWithLegacyFallbackAsync(metaPath, path, cancellationToken).ConfigureAwait(false);
            var etag = sidecar is null
                ? QuoteETag(await StorageStreams.HashFileAsync(path, cancellationToken).ConfigureAwait(false))
                : QuoteETag(sidecar.Sha256);

            if (!string.IsNullOrEmpty(options.IfMatch) && !MatchesETagCondition(options.IfMatch, etag))
            {
                return new ObjectPreconditionFailed(key);
            }

            if (!string.IsNullOrEmpty(options.IfNoneMatch) && MatchesETagCondition(options.IfNoneMatch, etag))
            {
                return new ObjectNotModified(key, etag);
            }

            long length = totalLength;
            ContentRangeInfo? contentRange = null;
            if (options.Range is { } range)
            {
                if (totalLength == 0 || range.Start >= totalLength)
                {
                    return new ObjectRangeNotSatisfiable(key, totalLength);
                }

                var start = range.Start;
                var end = range.End is { } requestedEnd ? Math.Min(requestedEnd, totalLength - 1) : totalLength - 1;
                length = (end - start) + 1;
                contentRange = new ContentRangeInfo(start, end, totalLength);
                fileStream.Seek(start, SeekOrigin.Begin);
            }

            if (options.MaxBytes is { } maxBytes && length > maxBytes)
            {
                return StorageError.TooLarge(maxBytes);
            }

            var contentType = sidecar?.ContentType ?? StorageStreams.DefaultContentType;
            var lastModified = sidecar?.LastModified ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            var metadata = sidecar?.Metadata ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var head = new ObjectHead(key, length, contentType, etag, lastModified, metadata, contentRange);
            Stream stream = contentRange is not null ? new RangeSegmentStream(fileStream, length) : fileStream;
            var reader = new ObjectStreamReader(stream, head, owner: null);
            transferred = true;
            return reader;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ObjectNotFound(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
            if (!transferred && fileStream is not null)
            {
                await fileStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<ObjectFileOutcome> GetToFileAsync(
        string key,
        string objectKey,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (!TryResolve(objectKey, out var path, out _, out var reason))
        {
            return StorageError.InvalidKey(reason);
        }

        if (!File.Exists(path))
        {
            return new ObjectNotFound(key);
        }

        var destination = Path.GetFullPath(destinationPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            await using var input = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StorageStreams.BufferBytes,
                useAsync: true);
            if (input.Length > maxBytes)
            {
                return StorageError.TooLarge(maxBytes);
            }

            var copied = await StorageStreams.CopyBoundedAsync(input, tempPath, maxBytes, cancellationToken)
                .ConfigureAwait(false);
            if (copied is not { } result)
            {
                return StorageError.TooLarge(maxBytes);
            }

            File.Move(tempPath, destination, overwrite: true);
            return new ObjectDownloaded(key, destination, result.SizeBytes, QuoteETag(result.Sha256), result.Sha256);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ObjectNotFound(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
            StorageStreams.DeleteQuietly(tempPath);
        }
    }

    public async ValueTask<ObjectBytesOutcome> GetBytesAsync(
        string key,
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason))
        {
            return StorageError.InvalidKey(reason);
        }

        if (!File.Exists(path))
        {
            return new ObjectNotFound(key);
        }

        try
        {
            await using var input = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StorageStreams.BufferBytes,
                useAsync: true);
            if (input.Length > maxBytes || input.Length > Array.MaxLength)
            {
                return StorageError.TooLarge(maxBytes);
            }

            var bytes = new byte[input.Length];
            await input.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            var sidecar = await ReadSidecarWithLegacyFallbackAsync(metaPath, path, cancellationToken).ConfigureAwait(false);
            return new ObjectBytes(
                key,
                bytes,
                sidecar?.ContentType ?? StorageStreams.DefaultContentType,
                QuoteETag(sidecar?.Sha256 ?? SigV4Signer.HexSha256(bytes)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ObjectNotFound(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
    }

    public async ValueTask<ObjectHeadOutcome> HeadAsync(
        string key,
        string objectKey,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason))
        {
            return StorageError.InvalidKey(reason);
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return new ObjectNotFound(key);
            }

            var sidecar = await ReadSidecarWithLegacyFallbackAsync(metaPath, path, cancellationToken).ConfigureAwait(false);
            return new ObjectHead(
                key,
                info.Length,
                sidecar?.ContentType ?? StorageStreams.DefaultContentType,
                sidecar is null ? string.Empty : QuoteETag(sidecar.Sha256),
                sidecar?.LastModified ?? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                sidecar?.Metadata ?? new Dictionary<string, string>(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ObjectNotFound(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
    }

    public ObjectDeleteOutcome Delete(string key, string objectKey)
    {
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason))
        {
            return StorageError.InvalidKey(reason);
        }

        try
        {
            File.Delete(path);
            StorageStreams.DeleteQuietly(metaPath);
            StorageStreams.DeleteQuietly(path + LegacySidecarSuffix);
            PruneEmptyParentDirectories(Path.GetDirectoryName(path), _bucketRoot);
            PruneEmptyParentDirectories(Path.GetDirectoryName(metaPath), _metaRoot);
            return new ObjectDeleted(key);
        }
        catch (DirectoryNotFoundException)
        {
            return new ObjectDeleted(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
    }

    public BatchDeleteOutcome DeleteBatch(IReadOnlyList<(string Key, string ObjectKey)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var deleted = 0;
        var failures = new List<BatchDeleteFailure>();
        foreach (var (key, objectKey) in items)
        {
            var outcome = Delete(key, objectKey);
            var ok = outcome switch
            {
                ObjectDeleted => true,
                StorageError err => RecordFailure(failures, key, err),
            };
            if (ok)
            {
                deleted++;
            }
        }

        return new BatchDeleteResult(deleted, failures);
    }

    public async ValueTask<ObjectCopyOutcome> CopyAsync(
        string sourceKey,
        string sourceObjectKey,
        string destinationKey,
        string destinationObjectKey,
        IReadOnlyDictionary<string, string>? metadata,
        string? contentType,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(sourceObjectKey, out var srcPath, out var srcMetaPath, out var srcReason))
        {
            return StorageError.InvalidKey(srcReason);
        }

        if (!TryResolve(destinationObjectKey, out var dstPath, out var dstMetaPath, out var dstReason))
        {
            return StorageError.InvalidKey(dstReason);
        }

        if (!File.Exists(srcPath))
        {
            return new ObjectNotFound(sourceKey);
        }

        var stagingPath = NewStagingPath();
        var metaStagingPath = NewStagingPath();
        try
        {
            Directory.CreateDirectory(_stagingRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(dstPath) ?? _bucketRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(dstMetaPath) ?? _metaRoot);
            File.Copy(srcPath, stagingPath, overwrite: true);

            var srcMeta = await ReadSidecarWithLegacyFallbackAsync(srcMetaPath, srcPath, cancellationToken).ConfigureAwait(false);
            var sha = srcMeta?.Sha256 ?? await StorageStreams.HashFileAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            var info = new FileInfo(stagingPath);
            var finalMeta = new LocalSidecar(
                string.IsNullOrWhiteSpace(contentType) ? srcMeta?.ContentType ?? StorageStreams.DefaultContentType : contentType,
                info.Length,
                sha,
                srcMeta?.Crc32C,
                _timeProvider.GetUtcNow(),
                metadata is not null
                    ? new Dictionary<string, string>(metadata, StringComparer.Ordinal)
                    : srcMeta?.Metadata ?? new Dictionary<string, string>(StringComparer.Ordinal));
            await WriteSidecarAsync(metaStagingPath, finalMeta, cancellationToken).ConfigureAwait(false);
            StorageStreams.DeleteQuietly(dstMetaPath);
            StorageStreams.DeleteQuietly(dstPath + LegacySidecarSuffix);
            File.Move(stagingPath, dstPath, overwrite: true);
            File.Move(metaStagingPath, dstMetaPath, overwrite: true);
            return new ObjectCopied(destinationKey, QuoteETag(sha));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ObjectNotFound(sourceKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
            StorageStreams.DeleteQuietly(stagingPath);
            StorageStreams.DeleteQuietly(metaStagingPath);
        }
    }

    public bool TryResolve(string objectKey, out string fullPath, out string metaPath, out string reason)
    {
        fullPath = string.Empty;
        metaPath = string.Empty;
        if (StorageKeyRules.ValidateKey(objectKey) is { } invalid)
        {
            reason = invalid;
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(_bucketRoot, objectKey));
        if (!candidate.StartsWith(_bucketRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            reason = $"Object key escapes bucket '{_bucket}'.";
            return false;
        }

        var candidateMeta = Path.GetFullPath(Path.Combine(_metaRoot, objectKey + ".meta"));
        if (!candidateMeta.StartsWith(_metaRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            reason = $"Object key escapes metadata root for bucket '{_bucket}'.";
            return false;
        }

        reason = string.Empty;
        fullPath = candidate;
        metaPath = candidateMeta;
        return true;
    }

    private string NewStagingPath() => Path.Combine(_stagingRoot, $"{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp");
}
