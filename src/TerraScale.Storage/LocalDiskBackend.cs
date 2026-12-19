using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Storage;

internal sealed partial class LocalDiskBackend : ObjectBackend
{
    private const string StagingDirectoryName = ".staging";

    private const string MetaDirectoryName = ".meta";

    private const string MultipartDirectoryName = ".multipart";

    private const string LegacySidecarSuffix = ".meta.json";

    private const int SmallStreamThresholdBytes = 1_048_576;

    private const int MaxKnownDirectories = 8_192;

    private static readonly Dictionary<string, string> EmptyMetadata = new(StringComparer.Ordinal);

    private readonly string _bucketRoot;
    private readonly string _metaRoot;
    private readonly string _stagingRoot;
    private readonly string _multipartRoot;
    private readonly StorageConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, byte> _knownDirectories = new(StringComparer.Ordinal);

    public LocalDiskBackend(StorageConfig config, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrEmpty(config.LocalDirectory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!StorageKeyRules.IsValidBucketName(config.Bucket))
        {
            throw new ArgumentException($"Bucket '{config.Bucket}' is not a valid bucket name.", nameof(config));
        }

        var root = Path.GetFullPath(config.LocalDirectory);
        _bucketRoot = Path.Combine(root, config.Bucket);
        _metaRoot = Path.Combine(root, MetaDirectoryName, config.Bucket);
        _stagingRoot = Path.Combine(root, StagingDirectoryName);
        _multipartRoot = Path.Combine(root, MultipartDirectoryName, config.Bucket);
        _config = config;
        _timeProvider = timeProvider;
        SweepAbandonedFiles();
    }

    public override async ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        string objectKey,
        Stream content,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason, skipSidecar: options.SkipSidecar))
        {
            return StorageError.InvalidKey(reason);
        }

        if (options.ContentLength is { } declared && declared > options.MaxBytes)
        {
            return StorageError.TooLarge(options.MaxBytes);
        }

        if (options.ContentLength is >= 0 and <= SmallStreamThresholdBytes)
        {
            return await PutSmallStreamAsync(key, path, metaPath, content, options, (int)options.ContentLength.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        return await PutLargeStreamAsync(key, path, metaPath, content, ReadOnlyMemory<byte>.Empty, options, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<ObjectPutOutcome> PutSmallStreamAsync(
        string key,
        string path,
        string metaPath,
        Stream content,
        ObjectPutOptions options,
        int declaredLength,
        CancellationToken cancellationToken)
    {
        var bufferLimit = declaredLength < SmallStreamThresholdBytes ? declaredLength + 1 : declaredLength;
        var rented = ArrayPool<byte>.Shared.Rent(bufferLimit);
        try
        {
            var size = 0;
            while (size < bufferLimit)
            {
                var read = await content.ReadAsync(rented.AsMemory(size, bufferLimit - size), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                size += read;
                if (size > options.MaxBytes)
                {
                    return StorageError.TooLarge(options.MaxBytes);
                }
            }

            if (size < declaredLength)
            {
                return StorageError.Io("Source stream ended before its declared length.");
            }

            if (size > declaredLength)
            {
                return await PutLargeStreamAsync(key, path, metaPath, content, rented.AsMemory(0, size), options, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (declaredLength == SmallStreamThresholdBytes)
            {
                var probe = ArrayPool<byte>.Shared.Rent(16);
                int extra;
                byte extraByte;
                try
                {
                    extra = await content.ReadAsync(probe.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                    extraByte = probe[0];
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(probe);
                }

                if (extra > 0)
                {
                    if (size + extra > options.MaxBytes)
                    {
                        return StorageError.TooLarge(options.MaxBytes);
                    }

                    var overflow = new byte[size + extra];
                    rented.AsSpan(0, size).CopyTo(overflow);
                    overflow[size] = extraByte;
                    return await PutLargeStreamAsync(key, path, metaPath, content, overflow, options, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            return await CommitBufferedPutAsync(key, path, metaPath, rented.AsMemory(0, size), options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async ValueTask<ObjectPutOutcome> PutLargeStreamAsync(
        string key,
        string path,
        string metaPath,
        Stream content,
        ReadOnlyMemory<byte> prefix,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        var stagingPath = NewStagingPath();
        var metaStagingPath = options.SkipSidecar ? null : NewStagingPath();
        var stagingMoved = false;
        var metaStagingMoved = false;
        var rented = ArrayPool<byte>.Shared.Rent(StorageStreams.BufferBytes);
        try
        {
            EnsureDirectoryExists(_stagingRoot);
            long size = 0;
            uint crc32C = 0;
            string sha;
            var prealloc = options.ContentLength is > SmallStreamThresholdBytes ? options.ContentLength.Value : 0L;
            using (var handle = OpenStagingWriteHandle(stagingPath, FileOptions.SequentialScan, prealloc))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                if (!prefix.IsEmpty)
                {
                    if (prefix.Length > options.MaxBytes)
                    {
                        return StorageError.TooLarge(options.MaxBytes);
                    }

                    hash.AppendData(prefix.Span);
                    if (options.ComputeCrc32C)
                    {
                        crc32C = Crc32C.Append(crc32C, prefix.Span);
                    }

                    RandomAccess.Write(handle, prefix.Span, 0);
                    size = prefix.Length;
                }

                int read;
                while ((read = await content.ReadAsync(rented.AsMemory(0, StorageStreams.BufferBytes), cancellationToken)
                    .ConfigureAwait(false)) > 0)
                {
                    if (read > options.MaxBytes - size)
                    {
                        return StorageError.TooLarge(options.MaxBytes);
                    }

                    var chunk = rented.AsSpan(0, read);
                    hash.AppendData(chunk);
                    if (options.ComputeCrc32C)
                    {
                        crc32C = Crc32C.Append(crc32C, chunk);
                    }

                    RandomAccess.Write(handle, chunk, size);
                    size += read;
                }

                if (options.ContentLength is { } declared && size < declared)
                {
                    return StorageError.Io("Source stream ended before its declared length.");
                }

                RandomAccess.FlushToDisk(handle);
                Span<byte> hashBytes = stackalloc byte[SHA256.HashSizeInBytes];
                hash.GetHashAndReset(hashBytes);
                sha = Convert.ToHexStringLower(hashBytes);
            }

            if (!string.IsNullOrEmpty(options.ExpectedSha256)
                && !string.Equals(sha, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return StorageError.ChecksumMismatch(options.ExpectedSha256, sha);
            }

            uint? finalCrc = options.ComputeCrc32C ? crc32C : null;
            if (options.SkipSidecar)
            {
                EnsureDirectoryExists(Path.GetDirectoryName(path) ?? _bucketRoot);
                CommitDurable(stagingPath, path);
                stagingMoved = true;
                return new ObjectPutResult(key, size, QuoteETag(sha), sha, finalCrc);
            }

            var contentType = string.IsNullOrWhiteSpace(options.ContentType) ? StorageStreams.DefaultContentType : options.ContentType;
            var sidecar = new LocalSidecar(
                contentType,
                size,
                sha,
                finalCrc,
                _timeProvider.GetUtcNow(),
                options.Metadata is null ? [] : new Dictionary<string, string>(options.Metadata, StringComparer.Ordinal));
            await WriteSidecarAsync(metaStagingPath!, sidecar, cancellationToken).ConfigureAwait(false);
            EnsureDirectoryExists(Path.GetDirectoryName(path) ?? _bucketRoot);
            EnsureDirectoryExists(Path.GetDirectoryName(metaPath) ?? _metaRoot);
            StorageStreams.DeleteQuietly(metaPath);
            StorageStreams.DeleteQuietly(path + LegacySidecarSuffix);
            CommitDurable(stagingPath, path);
            stagingMoved = true;
            CommitDurable(metaStagingPath!, metaPath);
            metaStagingMoved = true;
            return new ObjectPutResult(key, size, QuoteETag(sha), sha, finalCrc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            if (!stagingMoved)
            {
                StorageStreams.DeleteQuietly(stagingPath);
            }

            if (!metaStagingMoved && metaStagingPath is not null)
            {
                StorageStreams.DeleteQuietly(metaStagingPath);
            }
        }
    }

    public override async ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string objectKey,
        string filePath,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }

        await using (stream)
        {
            return await PutStreamAsync(key, objectKey, stream, options with { ContentLength = stream.Length }, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public override async ValueTask<ObjectPutOutcome> PutBytesAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason, skipSidecar: options.SkipSidecar))
        {
            return StorageError.InvalidKey(reason);
        }

        if (payload.Length > options.MaxBytes)
        {
            return StorageError.TooLarge(options.MaxBytes);
        }

        return await CommitBufferedPutAsync(key, path, metaPath, payload, options, cancellationToken)
            .ConfigureAwait(false);
    }

    public override async ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        string objectKey,
        ObjectGetOptions options,
        CancellationToken cancellationToken)
    {
        var hasPreconditions = !string.IsNullOrEmpty(options.IfMatch) || !string.IsNullOrEmpty(options.IfNoneMatch);
        var skipSidecar = options.SkipSidecar && !hasPreconditions;
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason, skipSidecar: skipSidecar))
        {
            return StorageError.InvalidKey(reason);
        }

        if (options.Range is { IsValid: false } requested)
        {
            return StorageError.InvalidRange(requested);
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
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var totalLength = fileStream.Length;
            LocalSidecar? sidecar = null;
            string etag;
            if (skipSidecar)
            {
                etag = string.Empty;
            }
            else
            {
                sidecar = await ReadSidecarWithLegacyFallbackAsync(metaPath, path, cancellationToken).ConfigureAwait(false);
                etag = sidecar is null ? string.Empty : QuoteETag(sidecar.Sha256);

                if (!string.IsNullOrEmpty(options.IfMatch) && !MatchesETagCondition(options.IfMatch, etag))
                {
                    return new ObjectPreconditionFailed(key);
                }

                if (!string.IsNullOrEmpty(options.IfNoneMatch) && MatchesETagCondition(options.IfNoneMatch, etag))
                {
                    return new ObjectNotModified(key, etag);
                }
            }

            var length = totalLength;
            ContentRangeInfo? contentRange = null;
            if (options.Range is { } range)
            {
                if (totalLength == 0 || range.Start >= totalLength)
                {
                    return new ObjectRangeNotSatisfiable(key, totalLength);
                }

                var end = range.End is { } requestedEnd ? Math.Min(requestedEnd, totalLength - 1) : totalLength - 1;
                length = (end - range.Start) + 1;
                contentRange = new ContentRangeInfo(range.Start, end, totalLength);
                fileStream.Seek(range.Start, SeekOrigin.Begin);
            }

            if (options.MaxBytes is { } maxBytes && length > maxBytes)
            {
                return StorageError.TooLarge(maxBytes);
            }

            var contentType = sidecar?.ContentType ?? StorageStreams.DefaultContentType;
            DateTimeOffset? lastModified = options.SkipSidecar && !hasPreconditions
                ? null
                : sidecar?.LastModified ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            var metadata = sidecar?.Metadata ?? EmptyMetadata;
            var head = new ObjectHead(key, length, contentType, etag, lastModified, metadata, contentRange);
            Stream stream = contentRange is not null ? new RangeSegmentStream(fileStream, length) : fileStream;
            transferred = true;
            return new ObjectStreamReader(stream, head, owner: null);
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

    public override async ValueTask<ObjectBytesOutcome> GetBytesAsync(
        string key,
        string objectKey,
        long maxBytes,
        bool skipSidecar,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason, skipSidecar: skipSidecar))
        {
            return StorageError.InvalidKey(reason);
        }

        try
        {
            byte[] bytes;
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, StorageStreams.BufferBytes, useAsync: true))
            {
                if (input.Length > maxBytes || input.Length > Array.MaxLength)
                {
                    return StorageError.TooLarge(maxBytes);
                }

                bytes = new byte[input.Length];
                await input.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            if (skipSidecar)
            {
                return new ObjectBytes(key, bytes, StorageStreams.DefaultContentType, string.Empty);
            }

            var sidecar = await ReadSidecarWithLegacyFallbackAsync(metaPath, path, cancellationToken).ConfigureAwait(false);
            return new ObjectBytes(
                key,
                bytes,
                sidecar?.ContentType ?? StorageStreams.DefaultContentType,
                sidecar is null ? string.Empty : QuoteETag(sidecar.Sha256));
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

    public override async ValueTask<ObjectHeadOutcome> HeadAsync(string key, string objectKey, CancellationToken cancellationToken)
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

    public override ValueTask<ObjectDeleteOutcome> DeleteAsync(string key, string objectKey, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Delete(key, objectKey));

    public override ValueTask<BatchDeleteOutcome> DeleteBatchAsync(
        IReadOnlyList<(string Key, string ObjectKey)> items,
        CancellationToken cancellationToken)
    {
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

        return ValueTask.FromResult<BatchDeleteOutcome>(new BatchDeleteResult(deleted, failures));
    }

    public override ValueTask<ObjectDeleteOutcome> AbortMultipartUploadAsync(
        string key,
        string objectKey,
        string uploadId,
        CancellationToken cancellationToken)
    {
        if (!Ulid.TryParse(uploadId, out _))
        {
            return ValueTask.FromResult<ObjectDeleteOutcome>(StorageError.InvalidKey("Multipart upload ID is invalid."));
        }

        DeleteDirectoryQuietly(Path.Combine(_multipartRoot, uploadId));
        return ValueTask.FromResult<ObjectDeleteOutcome>(new ObjectDeleted(key));
    }

    private ObjectDeleteOutcome Delete(string key, string objectKey)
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

    internal bool TryResolve(string objectKey, out string fullPath, out string metaPath, out string reason, bool skipSidecar = false)
    {
        fullPath = string.Empty;
        metaPath = string.Empty;
        if (StorageKeyRules.ValidateKey(objectKey) is { } invalid)
        {
            reason = invalid;
            return false;
        }

        if (objectKey.EndsWith(LegacySidecarSuffix, StringComparison.Ordinal))
        {
            reason = $"Object keys ending in '{LegacySidecarSuffix}' are reserved by the local backend.";
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(_bucketRoot, objectKey));
        if (!candidate.StartsWith(_bucketRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            reason = $"Object key escapes bucket '{_config.Bucket}'.";
            return false;
        }

        if (!skipSidecar)
        {
            var candidateMeta = Path.GetFullPath(Path.Combine(_metaRoot, objectKey + ".meta"));
            if (!candidateMeta.StartsWith(_metaRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                reason = $"Object key escapes bucket '{_config.Bucket}'.";
                return false;
            }

            metaPath = candidateMeta;
        }

        reason = string.Empty;
        fullPath = candidate;
        return true;
    }

    private string NewStagingPath() => Path.Combine(_stagingRoot, $"{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp");

    private void SweepAbandonedFiles()
    {
        var cutoff = (_timeProvider.GetUtcNow() - _config.TransferTimeout).UtcDateTime;
        try
        {
            if (Directory.Exists(_stagingRoot))
            {
                foreach (var file in Directory.EnumerateFiles(_stagingRoot))
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        StorageStreams.DeleteQuietly(file);
                    }
                }
            }

            if (Directory.Exists(_multipartRoot))
            {
                foreach (var directory in Directory.EnumerateDirectories(_multipartRoot))
                {
                    if (Directory.GetLastWriteTimeUtc(directory) < cutoff)
                    {
                        DeleteDirectoryQuietly(directory);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }

    private void EnsureDirectoryExists(string directory)
    {
        if (_knownDirectories.ContainsKey(directory))
        {
            return;
        }

        DurableFiles.CreateDirectory(directory);
        RememberDirectory(directory);
    }

    private void RecreateDirectory(string directory)
    {
        _knownDirectories.TryRemove(directory, out _);
        DurableFiles.CreateDirectory(directory);
        RememberDirectory(directory);
    }

    private void RememberDirectory(string directory)
    {
        if (_knownDirectories.Count >= MaxKnownDirectories)
        {
            _knownDirectories.Clear();
        }

        _knownDirectories.TryAdd(directory, 0);
    }

    private SafeFileHandle OpenStagingWriteHandle(string stagingPath, FileOptions options, long preallocationSize)
    {
        try
        {
            return File.OpenHandle(
                stagingPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                options,
                preallocationSize: preallocationSize);
        }
        catch (DirectoryNotFoundException)
        {
            RecreateDirectory(_stagingRoot);
            return File.OpenHandle(
                stagingPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                options,
                preallocationSize: preallocationSize);
        }
    }

    private void CommitDurable(string stagingPath, string destinationPath)
    {
        try
        {
            DurableFiles.Commit(stagingPath, destinationPath);
        }
        catch (DirectoryNotFoundException)
        {
            RecreateDirectory(Path.GetDirectoryName(destinationPath) ?? ".");
            DurableFiles.Commit(stagingPath, destinationPath);
        }
    }

    private static bool RecordFailure(List<BatchDeleteFailure> failures, string key, StorageError error)
    {
        failures.Add(new BatchDeleteFailure(key, error.Code, error.Detail));
        return false;
    }

    private static string QuoteETag(string sha) => $"\"{sha}\"";
}
