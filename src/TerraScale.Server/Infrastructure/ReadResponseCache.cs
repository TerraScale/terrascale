using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure;

public enum ReadCacheKind : byte
{
    GetDocument = 1,
    ListDocuments = 2,
    Aggregate = 3,
    SearchPost = 4,
    SearchGet = 5,
    QueryPost = 6,
}

public readonly struct ReadCacheKey(
    ReadCacheKind kind,
    string databaseKey,
    string collection,
    string documentId,
    string? queryKey) : IEquatable<ReadCacheKey>
{
    public ReadCacheKind Kind { get; } = kind;

    public string DatabaseKey { get; } = databaseKey;

    public string Collection { get; } = collection;

    public string DocumentId { get; } = documentId;

    public string? QueryKey { get; } = queryKey;

    internal int EstimatedBytes =>
        ((DatabaseKey?.Length ?? 0) + (Collection?.Length ?? 0) + (DocumentId?.Length ?? 0) + (QueryKey?.Length ?? 0)) * 2 + 64;

    public bool Equals(ReadCacheKey other) =>
        Kind == other.Kind
        && string.Equals(DatabaseKey, other.DatabaseKey, StringComparison.Ordinal)
        && string.Equals(Collection, other.Collection, StringComparison.Ordinal)
        && string.Equals(DocumentId, other.DocumentId, StringComparison.Ordinal)
        && string.Equals(QueryKey, other.QueryKey, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is ReadCacheKey other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(DatabaseKey, StringComparer.Ordinal);
        hash.Add(Collection, StringComparer.Ordinal);
        hash.Add(DocumentId, StringComparer.Ordinal);
        hash.Add(QueryKey, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public static bool operator ==(ReadCacheKey left, ReadCacheKey right) => left.Equals(right);

    public static bool operator !=(ReadCacheKey left, ReadCacheKey right) => !left.Equals(right);
}

public sealed class ReadCacheEntry(
    byte[] payload,
    int itemCount,
    long writeEpoch,
    int estimatedBytes,
    string contentType = ReadResponseCache.DefaultContentType,
    string? etag = null,
    string? bookmark = null,
    string[]? cacheTags = null)
{
    private string? _etag = etag;
    private string[]? _cacheTags = cacheTags;

    internal int Accessed;

    public byte[] Payload { get; } = payload;

    public ReadOnlyMemory<byte> PayloadMemory => Payload;

    public int ItemCount { get; } = itemCount;

    public long WriteEpoch { get; } = writeEpoch;

    public string ContentType { get; } = contentType;

    public string? Bookmark { get; } = bookmark;

    public string? ETag => Volatile.Read(ref _etag);

    public string[]? CacheTags => Volatile.Read(ref _cacheTags);

    internal int EstimatedBytes { get; } = estimatedBytes;

    public string GetOrComputeETag()
    {
        if (Volatile.Read(ref _etag) is { } existing)
        {
            return existing;
        }

        var computed = ReadCacheHeaders.ComputeWeakEtag(Payload);
        return Interlocked.CompareExchange(ref _etag, computed, null) ?? computed;
    }

    public void SetCacheTags(string[] tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        Volatile.Write(ref _cacheTags, tags);
    }
}

public sealed class ReadResponseCache
{
    public const string MaxBytesVariable = "TS_READ_CACHE_MAX_BYTES";
    public const long DefaultMaxBytes = 64L * 1024 * 1024;
    public const int MaxEntryBytes = 256 * 1024;
    public const int MaxQueryKeyLength = 4096;
    public const string DefaultContentType = "application/json; charset=utf-8";

    private const int EntryOverheadBytes = 192;
    private const int PipeChunkSize = 65536;
    private const int MaxPooledKeyBufferCapacity = 16384;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? s_keyBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? s_keyWriter;

    private readonly long _maxBytes;
    private readonly ConcurrentDictionary<ReadCacheKey, ReadCacheEntry> _entries = new();
    private readonly Queue<ReadCacheKey> _clock = new();
    private readonly Lock _writeGate = new();
    private long _currentBytes;

    public ReadResponseCache()
        : this(ReadMaxBytes())
    {
    }

    public ReadResponseCache(long maxBytes)
    {
        _maxBytes = Math.Max(0L, maxBytes);
    }

    public bool IsEnabled => _maxBytes > 0;

    public long MaxBytes => _maxBytes;

    public long CurrentBytes => Volatile.Read(ref _currentBytes);

    public int Count => _entries.Count;

    public static long ReadMaxBytes() =>
        long.TryParse(Environment.GetEnvironmentVariable(MaxBytesVariable)?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
            ? Math.Max(0L, bytes)
            : DefaultMaxBytes;

    public bool TryGet(in ReadCacheKey key, long currentWriteEpoch, [NotNullWhen(true)] out ReadCacheEntry? entry)
    {
        if (!IsEnabled)
        {
            entry = null;
            return false;
        }

        if (!_entries.TryGetValue(key, out var found))
        {
            entry = null;
            return false;
        }

        if (found.WriteEpoch == currentWriteEpoch)
        {
            if (Volatile.Read(ref found.Accessed) == 0)
            {
                Volatile.Write(ref found.Accessed, 1);
            }

            entry = found;
            return true;
        }

        if (_entries.TryRemove(KeyValuePair.Create(key, found)))
        {
            Interlocked.Add(ref _currentBytes, -found.EstimatedBytes);
        }

        entry = null;
        return false;
    }

    public ReadCacheEntry? Set(
        in ReadCacheKey key,
        ReadOnlySpan<byte> payload,
        int itemCount,
        long writeEpoch,
        string contentType = DefaultContentType,
        string? etag = null,
        string? bookmark = null,
        string[]? cacheTags = null)
    {
        if (!IsEnabled || payload.IsEmpty || payload.Length > MaxEntryBytes)
        {
            return null;
        }

        var estimatedBytes = payload.Length + key.EstimatedBytes + EntryOverheadBytes;
        if (estimatedBytes > _maxBytes)
        {
            return null;
        }

        var copy = payload.ToArray();
        var created = new ReadCacheEntry(copy, itemCount, writeEpoch, estimatedBytes, contentType, etag, bookmark, cacheTags);

        lock (_writeGate)
        {
            while (true)
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    if (existing.WriteEpoch > writeEpoch)
                    {
                        return null;
                    }

                    if (_entries.TryUpdate(key, created, existing))
                    {
                        Interlocked.Add(ref _currentBytes, created.EstimatedBytes - existing.EstimatedBytes);
                        break;
                    }

                    continue;
                }

                if (_entries.TryAdd(key, created))
                {
                    _clock.Enqueue(key);
                    Interlocked.Add(ref _currentBytes, created.EstimatedBytes);
                    break;
                }
            }

            EvictIfNeeded(in key);
        }

        return created;
    }

    public static bool TryBuildGetDocumentQueryKey(string? include, string? select, out string? key)
    {
        if (string.IsNullOrEmpty(include) && string.IsNullOrEmpty(select))
        {
            key = null;
            return true;
        }

        var includeLen = include?.Length ?? 0;
        var selectLen = select?.Length ?? 0;
        if (includeLen + selectLen + 16 > MaxQueryKeyLength)
        {
            key = null;
            return false;
        }

        key = $"{includeLen.ToString(CultureInfo.InvariantCulture)}:{include ?? string.Empty}\0{selectLen.ToString(CultureInfo.InvariantCulture)}:{select ?? string.Empty}";
        return true;
    }

    public static bool TryBuildQueryStringKey(QueryString queryString, out string? key)
    {
        var raw = queryString.Value;
        if (string.IsNullOrEmpty(raw))
        {
            key = null;
            return true;
        }

        if (raw.Length > MaxQueryKeyLength)
        {
            key = null;
            return false;
        }

        key = raw;
        return true;
    }

    public static bool TryBuildJsonRequestKey<T>(T request, out string? key)
    {
        var buffer = RentKeyBuffer();
        var writer = RentKeyWriter(buffer);
        try
        {
            JsonSerializer.Serialize(writer, request, ServerJson.Options);
            writer.Flush();
            if (buffer.WrittenCount > MaxQueryKeyLength)
            {
                key = null;
                return false;
            }

            key = Encoding.UTF8.GetString(buffer.WrittenSpan);
            return true;
        }
        finally
        {
            ReturnKeyWriter(writer);
            ReturnKeyBuffer(buffer);
        }
    }

    public static IResult RawResult(ReadCacheEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new CachedReadResult(entry);
    }

    public static IResult CacheableResult(ReadCacheEntry entry, ServerConfig config, string[] tags)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tags);
        return new CacheableCachedReadResult(entry, config, tags);
    }

    private void EvictIfNeeded(in ReadCacheKey protectedKey)
    {
        var budget = _maxBytes;
        if (Volatile.Read(ref _currentBytes) <= budget)
        {
            CompactDeadClockEntries();
            return;
        }

        var scans = 0;
        var maxScans = (_clock.Count * 2) + 1;
        while (Volatile.Read(ref _currentBytes) > budget && _clock.Count > 0 && scans < maxScans)
        {
            scans++;
            var candidateKey = _clock.Dequeue();
            if (!_entries.TryGetValue(candidateKey, out var candidate))
            {
                continue;
            }

            if (candidateKey.Equals(protectedKey))
            {
                _clock.Enqueue(candidateKey);
                if (_entries.Count <= 1)
                {
                    break;
                }

                continue;
            }

            if (Volatile.Read(ref candidate.Accessed) != 0)
            {
                Volatile.Write(ref candidate.Accessed, 0);
                _clock.Enqueue(candidateKey);
                continue;
            }

            if (_entries.TryRemove(KeyValuePair.Create(candidateKey, candidate)))
            {
                Interlocked.Add(ref _currentBytes, -candidate.EstimatedBytes);
            }
        }
    }

    private void CompactDeadClockEntries()
    {
        if (_clock.Count <= (_entries.Count * 2) + 1024)
        {
            return;
        }

        var budget = Math.Min(64, _clock.Count);
        for (var i = 0; i < budget; i++)
        {
            var candidateKey = _clock.Dequeue();
            if (_entries.ContainsKey(candidateKey))
            {
                _clock.Enqueue(candidateKey);
            }
        }
    }

    private static ArrayBufferWriter<byte> RentKeyBuffer()
    {
        var buffer = s_keyBuffer;
        if (buffer is not null)
        {
            s_keyBuffer = null;
            buffer.ResetWrittenCount();
            return buffer;
        }

        return new ArrayBufferWriter<byte>(512);
    }

    private static void ReturnKeyBuffer(ArrayBufferWriter<byte> buffer)
    {
        buffer.ResetWrittenCount();
        if (buffer.Capacity <= MaxPooledKeyBufferCapacity)
        {
            s_keyBuffer = buffer;
        }
    }

    private static Utf8JsonWriter RentKeyWriter(ArrayBufferWriter<byte> buffer)
    {
        var writer = s_keyWriter;
        if (writer is not null)
        {
            s_keyWriter = null;
            writer.Reset(buffer);
            return writer;
        }

        return new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });
    }

    private static void ReturnKeyWriter(Utf8JsonWriter writer)
    {
        writer.Reset();
        s_keyWriter = writer;
    }

    private static Task WritePayloadAsync(HttpContext httpContext, ReadCacheEntry entry)
    {
        var payload = entry.Payload;
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = entry.ContentType;
        response.ContentLength = payload.Length;
        if (entry.Bookmark is { Length: > 0 } bookmark)
        {
            response.Headers[ReadCacheHeaders.BookmarkHeader] = bookmark;
        }

        var pipe = response.BodyWriter;
        CopyToPipe(pipe, payload);
        var flush = pipe.FlushAsync(httpContext.RequestAborted);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
    }

    private static void CopyToPipe(PipeWriter pipe, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            var dest = pipe.GetSpan(Math.Min(source.Length, PipeChunkSize));
            var toCopy = Math.Min(source.Length, dest.Length);
            source[..toCopy].CopyTo(dest);
            pipe.Advance(toCopy);
            source = source[toCopy..];
        }
    }

    private static async Task AwaitFlushAsync(ValueTask<FlushResult> flush) => await flush;

    private sealed class CachedReadResult(ReadCacheEntry entry) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            return WritePayloadAsync(httpContext, entry);
        }
    }

    private sealed class CacheableCachedReadResult(ReadCacheEntry entry, ServerConfig config, string[] tags) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var etag = entry.GetOrComputeETag();
            var response = httpContext.Response;
            ReadCacheHeaders.ApplyCacheableRead(response, config.ReadCdnTtlSeconds, config.ReadCdnSwrSeconds, etag, tags);
            if (ReadCacheHeaders.MatchesIfNoneMatch(httpContext.Request, etag))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                return Task.CompletedTask;
            }

            return WritePayloadAsync(httpContext, entry);
        }
    }
}
