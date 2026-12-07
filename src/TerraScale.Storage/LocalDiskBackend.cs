using System.Buffers;
using System.Security.Cryptography;

namespace TerraScale.Storage;

internal sealed partial class LocalDiskBackend : ObjectBackend
{
    private const string StagingDirectoryName = ".staging";

    private const string MetaDirectoryName = ".meta";

    private const string MultipartDirectoryName = ".multipart";

    private const string LegacySidecarSuffix = ".meta.json";

    private readonly string _bucketRoot;
    private readonly string _metaRoot;
    private readonly string _stagingRoot;
    private readonly string _multipartRoot;
    private readonly StorageConfig _config;
    private readonly TimeProvider _timeProvider;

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
            DurableFiles.CreateDirectory(_stagingRoot);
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
                output.Flush(flushToDisk: true);
                sha = Convert.ToHexStringLower(hash.GetCurrentHash());
            }

            if (!string.IsNullOrEmpty(options.ExpectedSha256)
                && !string.Equals(sha, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return StorageError.ChecksumMismatch(options.ExpectedSha256, sha);
            }

            uint? finalCrc = options.ComputeCrc32C ? crc32C : null;
            var sidecar = new LocalSidecar(
                options.ContentType,
                size,
                sha,
                finalCrc,
                _timeProvider.GetUtcNow(),
                options.Metadata is null ? [] : new Dictionary<string, string>(options.Metadata, StringComparer.Ordinal));
            await WriteSidecarAsync(metaStagingPath, sidecar, cancellationToken).ConfigureAwait(false);
            DurableFiles.CreateDirectory(Path.GetDirectoryName(path) ?? _bucketRoot);
            DurableFiles.CreateDirectory(Path.GetDirectoryName(metaPath) ?? _metaRoot);
            StorageStreams.DeleteQuietly(metaPath);
            StorageStreams.DeleteQuietly(path + LegacySidecarSuffix);
            DurableFiles.Commit(stagingPath, path);
            DurableFiles.Commit(metaStagingPath, metaPath);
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
            stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, StorageStreams.BufferBytes, useAsync: true);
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
        await using var stream = new MemoryStream(payload.ToArray(), writable: false);
        return await PutStreamAsync(key, objectKey, stream, options with { ContentLength = payload.Length }, cancellationToken)
            .ConfigureAwait(false);
    }

    public override async ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        string objectKey,
        ObjectGetOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason))
        {
            return StorageError.InvalidKey(reason);
        }

        FileStream? fileStream = null;
        var transferred = false;
        try
        {
            fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, StorageStreams.BufferBytes, useAsync: true);
            var totalLength = fileStream.Length;
            var sidecar = await ReadSidecarWithLegacyFallbackAsync(metaPath, path, cancellationToken).ConfigureAwait(false);
            var etag = sidecar is null ? string.Empty : QuoteETag(sidecar.Sha256);
            if (!string.IsNullOrEmpty(options.IfMatch) && !MatchesETagCondition(options.IfMatch, etag))
            {
                return new ObjectPreconditionFailed(key);
            }

            if (!string.IsNullOrEmpty(options.IfNoneMatch) && MatchesETagCondition(options.IfNoneMatch, etag))
            {
                return new ObjectNotModified(key, etag);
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

            var head = new ObjectHead(
                key,
                length,
                sidecar?.ContentType ?? StorageStreams.DefaultContentType,
                etag,
                sidecar?.LastModified ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero),
                sidecar?.Metadata ?? new Dictionary<string, string>(StringComparer.Ordinal),
                contentRange);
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
        CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var metaPath, out var reason))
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

    private bool TryResolve(string objectKey, out string fullPath, out string metaPath, out string reason)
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
        var candidateMeta = Path.GetFullPath(Path.Combine(_metaRoot, objectKey + ".meta"));
        if (!candidate.StartsWith(_bucketRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !candidateMeta.StartsWith(_metaRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            reason = $"Object key escapes bucket '{_config.Bucket}'.";
            return false;
        }

        reason = string.Empty;
        fullPath = candidate;
        metaPath = candidateMeta;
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

    private static bool RecordFailure(List<BatchDeleteFailure> failures, string key, StorageError error)
    {
        failures.Add(new BatchDeleteFailure(key, error.Code, error.Detail));
        return false;
    }

    private static string QuoteETag(string sha) => $"\"{sha}\"";
}
