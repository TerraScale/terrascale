using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace TerraScale.Storage;

internal sealed partial class LocalDiskBackend
{
    public override ValueTask<ObjectListPageOutcome> ListPageAsync(
        ObjectListOptions options,
        string objectPrefix,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(ListPage(options, objectPrefix, _config.FromObjectKey));

    private async ValueTask<ObjectPutOutcome> CommitBufferedPutAsync(
        string key,
        string path,
        string metaPath,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        Span<byte> shaBytes = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload.Span, shaBytes);
        var sha = Convert.ToHexStringLower(shaBytes);
        if (!string.IsNullOrEmpty(options.ExpectedSha256)
            && !string.Equals(sha, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return StorageError.ChecksumMismatch(options.ExpectedSha256, sha);
        }

        uint? finalCrc = options.ComputeCrc32C ? Crc32C.Compute(payload.Span) : null;
        var stagingPath = NewStagingPath();
        var metaStagingPath = options.SkipSidecar ? null : NewStagingPath();
        var stagingMoved = false;
        var metaStagingMoved = false;
        try
        {
            DurableFiles.CreateDirectory(_stagingRoot);
            WriteFileDirect(stagingPath, payload.Span);

            if (options.SkipSidecar)
            {
                DurableFiles.CreateDirectory(Path.GetDirectoryName(path) ?? _bucketRoot);
                CommitDurable(stagingPath, path);
                stagingMoved = true;
                return new ObjectPutResult(key, payload.Length, QuoteETag(sha), sha, finalCrc);
            }

            var contentType = string.IsNullOrWhiteSpace(options.ContentType) ? StorageStreams.DefaultContentType : options.ContentType;
            var meta = new LocalSidecar(
                contentType,
                payload.Length,
                sha,
                finalCrc,
                _timeProvider.GetUtcNow(),
                options.Metadata is null ? [] : new Dictionary<string, string>(options.Metadata, StringComparer.Ordinal));

            await WriteSidecarAsync(metaStagingPath!, meta, cancellationToken).ConfigureAwait(false);
            DurableFiles.CreateDirectory(Path.GetDirectoryName(path) ?? _bucketRoot);
            DurableFiles.CreateDirectory(Path.GetDirectoryName(metaPath) ?? _metaRoot);
            StorageStreams.DeleteQuietly(metaPath);
            StorageStreams.DeleteQuietly(path + LegacySidecarSuffix);
            CommitDurable(stagingPath, path);
            stagingMoved = true;
            CommitDurable(metaStagingPath!, metaPath);
            metaStagingMoved = true;
            return new ObjectPutResult(key, payload.Length, QuoteETag(sha), sha, finalCrc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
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

    private static void WriteFileDirect(string stagingPath, ReadOnlySpan<byte> data)
    {
        using var handle = File.OpenHandle(
            stagingPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            FileOptions.None,
            preallocationSize: data.Length);
        if (!data.IsEmpty)
        {
            RandomAccess.Write(handle, data, 0);
        }

        RandomAccess.FlushToDisk(handle);
    }

    private ObjectListPageOutcome ListPage(ObjectListOptions options, string objectPrefix, Func<string, string> fromObjectKey)
    {
        var searchRoot = _bucketRoot;
        var lastSlash = objectPrefix.LastIndexOf('/');
        if (lastSlash > 0)
        {
            var dirPrefix = objectPrefix[..lastSlash];
            var candidate = Path.GetFullPath(Path.Combine(_bucketRoot, dirPrefix));
            if (candidate.StartsWith(_bucketRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                searchRoot = candidate;
            }
        }

        if (!Directory.Exists(searchRoot))
        {
            return new ObjectListPage([], [], false, null);
        }

        var maxKeys = Math.Clamp(options.MaxKeys, 1, 1000);
        try
        {
            var matched = new List<(string ObjectKey, FileInfo Info)>();
            foreach (var file in new DirectoryInfo(searchRoot).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (file.Name.EndsWith(LegacySidecarSuffix, StringComparison.Ordinal))
                {
                    continue;
                }

                var objectKey = Path.GetRelativePath(_bucketRoot, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (objectKey.StartsWith(objectPrefix, StringComparison.Ordinal))
                {
                    matched.Add((objectKey, file));
                }
            }

            matched.Sort(static (left, right) => string.CompareOrdinal(left.ObjectKey, right.ObjectKey));

            var entries = new List<(string SortKey, ObjectSummary? Object, string? CommonPrefix)>();
            var seenPrefixes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (objectKey, info) in matched)
            {
                if (!string.IsNullOrEmpty(options.Delimiter))
                {
                    var relative = objectKey[objectPrefix.Length..];
                    var delimIdx = relative.IndexOf(options.Delimiter, StringComparison.Ordinal);
                    if (delimIdx >= 0)
                    {
                        var commonPrefix = objectKey[..(objectPrefix.Length + delimIdx + options.Delimiter.Length)];
                        if (seenPrefixes.Add(commonPrefix))
                        {
                            entries.Add((commonPrefix, null, commonPrefix));
                        }

                        continue;
                    }
                }

                entries.Add((
                    objectKey,
                    new ObjectSummary(fromObjectKey(objectKey), info.Length, string.Empty, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)),
                    null));
            }

            entries.Sort(static (left, right) => string.CompareOrdinal(left.SortKey, right.SortKey));

            var startIndex = 0;
            if (!string.IsNullOrEmpty(options.ContinuationToken))
            {
                while (startIndex < entries.Count
                    && string.CompareOrdinal(entries[startIndex].SortKey, options.ContinuationToken) <= 0)
                {
                    startIndex++;
                }
            }

            var objects = new List<ObjectSummary>();
            var commonPrefixes = new List<string>();
            var endIndex = Math.Min(entries.Count, startIndex + maxKeys);
            for (var i = startIndex; i < endIndex; i++)
            {
                if (entries[i].Object is { } obj)
                {
                    objects.Add(obj);
                }
                else if (entries[i].CommonPrefix is { } cp)
                {
                    commonPrefixes.Add(fromObjectKey(cp));
                }
            }

            var isTruncated = endIndex < entries.Count;
            var nextToken = isTruncated && endIndex > startIndex ? entries[endIndex - 1].SortKey : null;
            return new ObjectListPage(objects, commonPrefixes, isTruncated, nextToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
    }

    private static void PruneEmptyParentDirectories(string? directory, string stopAtRoot)
    {
        var normalizedStop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAtRoot));
        var current = directory;
        while (!string.IsNullOrEmpty(current))
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
            if (string.Equals(normalized, normalizedStop, StringComparison.Ordinal)
                || !normalized.StartsWith(normalizedStop + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                break;
            }

            try
            {
                if (Directory.EnumerateFileSystemEntries(normalized).Any())
                {
                    break;
                }

                Directory.Delete(normalized, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            current = Path.GetDirectoryName(normalized);
        }
    }

    private static async ValueTask<LocalSidecar?> ReadSidecarWithLegacyFallbackAsync(
        string metaPath,
        string objectPath,
        CancellationToken cancellationToken) =>
        await ReadSidecarAsync(metaPath, cancellationToken).ConfigureAwait(false)
        ?? await ReadSidecarAsync(objectPath + LegacySidecarSuffix, cancellationToken).ConfigureAwait(false);

    private static bool MatchesETagCondition(string headerValue, string actualETag)
    {
        var trimmed = headerValue.Trim();
        if (string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return true;
        }

        var normalizedActual = NormalizeETag(actualETag);
        foreach (var token in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(NormalizeETag(token), normalizedActual, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeETag(string etag)
    {
        var span = etag.AsSpan().Trim();
        if (span.StartsWith("W/", StringComparison.Ordinal))
        {
            span = span[2..];
        }

        return span.Trim('"').ToString();
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }

    private static async ValueTask WriteSidecarAsync(string path, LocalSidecar sidecar, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await using (var writer = new Utf8JsonWriter(stream))
        {
            WriteSidecarJson(writer, sidecar);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        stream.Flush(flushToDisk: true);
    }

    private static void WriteSidecarJson(Utf8JsonWriter writer, LocalSidecar sidecar)
    {
        writer.WriteStartObject();
        writer.WriteString("contentType", sidecar.ContentType);
        writer.WriteNumber("sizeBytes", sidecar.SizeBytes);
        writer.WriteString("sha256", sidecar.Sha256);
        if (sidecar.Crc32C is { } crc)
        {
            writer.WriteNumber("crc32c", crc);
        }

        writer.WriteString("lastModified", sidecar.LastModified.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteStartObject("metadata");
        foreach (var (k, v) in sidecar.Metadata)
        {
            writer.WriteString(k, v);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static async ValueTask<LocalSidecar?> ReadSidecarAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;
            var contentType = root.TryGetProperty("contentType", out var ct) && ct.ValueKind == JsonValueKind.String
                ? ct.GetString() ?? StorageStreams.DefaultContentType
                : StorageStreams.DefaultContentType;
            var sizeBytes = root.TryGetProperty("sizeBytes", out var sz) && sz.TryGetInt64(out var parsedSize) ? parsedSize : 0;
            var sha256 = root.TryGetProperty("sha256", out var sh) && sh.ValueKind == JsonValueKind.String
                ? sh.GetString() ?? string.Empty
                : string.Empty;
            uint? crc32C = root.TryGetProperty("crc32c", out var crcProp) && crcProp.TryGetUInt32(out var parsedCrc)
                ? parsedCrc
                : null;
            var lastModified = root.TryGetProperty("lastModified", out var lm)
                && lm.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(lm.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedLm)
                ? parsedLm
                : DateTimeOffset.MinValue;
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("metadata", out var metaProp) && metaProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in metaProp.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        metadata[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }
            }

            return new LocalSidecar(contentType, sizeBytes, sha256, crc32C, lastModified, metadata);
        }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return null;
        }
    }

    private sealed record LocalSidecar(
        string ContentType,
        long SizeBytes,
        string Sha256,
        uint? Crc32C,
        DateTimeOffset LastModified,
        Dictionary<string, string> Metadata);

    private sealed class RangeSegmentStream(Stream inner, long segmentLength) : Stream
    {
        private readonly long _length = segmentLength;
        private long _remaining = segmentLength;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _length - _remaining;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken)
                .ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Stream.DisposeAsync invokes synchronous Dispose which would double-dispose the wrapped stream.")]
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }
    }
}
