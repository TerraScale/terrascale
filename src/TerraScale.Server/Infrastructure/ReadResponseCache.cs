using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

public enum ReadCacheKind : byte
{
    GetDocument = 1,
    ListDocuments = 2,
    Aggregate = 3,
    SearchPost = 4,
    SearchGet = 5,
    QueryPost = 6,
    Count = 7,
    VectorSearch = 8,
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

internal readonly struct RawReadCacheKey(
    ReadCacheKind kind,
    string databaseKey,
    string collection,
    AuthTokenDigest bodyHash) : IEquatable<RawReadCacheKey>
{
    public ReadCacheKind Kind { get; } = kind;

    public string DatabaseKey { get; } = databaseKey;

    public string Collection { get; } = collection;

    public AuthTokenDigest BodyHash { get; } = bodyHash;

    internal int EstimatedBytes =>
        ((DatabaseKey?.Length ?? 0) + (Collection?.Length ?? 0)) * 2 + 64;

    public bool Equals(RawReadCacheKey other) =>
        Kind == other.Kind
        && BodyHash == other.BodyHash
        && string.Equals(DatabaseKey, other.DatabaseKey, StringComparison.Ordinal)
        && string.Equals(Collection, other.Collection, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is RawReadCacheKey other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(DatabaseKey, StringComparer.Ordinal);
        hash.Add(Collection, StringComparer.Ordinal);
        hash.Add(BodyHash);
        return hash.ToHashCode();
    }

    public static bool operator ==(RawReadCacheKey left, RawReadCacheKey right) => left.Equals(right);

    public static bool operator !=(RawReadCacheKey left, RawReadCacheKey right) => !left.Equals(right);
}

public sealed class ReadCacheEntry(
    byte[] payload,
    int itemCount,
    long writeEpoch,
    int estimatedBytes,
    string contentType = ReadResponseCache.DefaultContentType,
    string? etag = null,
    string? bookmark = null,
    string[]? cacheTags = null,
    byte[]? rawRequestUtf8 = null) : IResult
{
    private string? _etag = etag is null ? null : ReadCacheHeaders.FormatEtag(etag);
    private string[]? _cacheTags = cacheTags;
    private string? _joinedCacheTags = cacheTags is null ? null : ReadCacheHeaders.JoinTags(cacheTags);
    private ReadResponseCache.CacheableCachedReadResult? _cacheableResult;

    internal int Accessed;
    internal ReadResponseCache? Owner;
    private byte[]? _brotli;
    private byte[]? _gzip;

    public byte[] Payload { get; } = payload;

    public int ItemCount { get; } = itemCount;

    public long WriteEpoch { get; } = writeEpoch;

    public string ContentType { get; } = contentType;

    public string? Bookmark { get; } = bookmark;

    public string[]? CacheTags => Volatile.Read(ref _cacheTags);

    internal byte[]? RawRequestUtf8 { get; } = rawRequestUtf8;

    internal int EstimatedBytes { get; private set; } = estimatedBytes;

    internal byte[]? Encoded(ThresholdCompressionKind kind) =>
        kind == ThresholdCompressionKind.Brotli ? Volatile.Read(ref _brotli) : Volatile.Read(ref _gzip);

    internal void StoreEncoded(ThresholdCompressionKind kind, ReadOnlySpan<byte> payload, int cost)
    {
        ref var slot = ref (kind == ThresholdCompressionKind.Brotli ? ref _brotli : ref _gzip);
        Volatile.Write(ref slot, payload.ToArray());
        EstimatedBytes += cost;
    }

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
        var joined = ReadCacheHeaders.JoinTags(tags);
        Volatile.Write(ref _joinedCacheTags, joined);
        Volatile.Write(ref _cacheTags, tags);
    }

    internal IResult GetOrCreateCacheableResult(ServerConfig config, string[] tags)
    {
        var ttl = config.ReadCdnTtlSeconds;
        var swr = config.ReadCdnSwrSeconds;
        if (Volatile.Read(ref _cacheableResult) is { } existing && existing.Matches(ttl, swr, tags))
        {
            return existing;
        }

        var etag = GetOrComputeETag();
        var cdnControl = ReadCacheHeaders.FormatCdnCacheControl(ttl, swr);
        var joinedTags = ReferenceEquals(tags, Volatile.Read(ref _cacheTags)) && Volatile.Read(ref _joinedCacheTags) is { } cachedJoined
            ? cachedJoined
            : ReadCacheHeaders.JoinTags(tags);
        var created = new ReadResponseCache.CacheableCachedReadResult(this, ttl, swr, tags, cdnControl, etag, joinedTags);
        Volatile.Write(ref _cacheableResult, created);
        return created;
    }

    Task IResult.ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return ReadResponseCache.WritePayloadAsync(httpContext, this);
    }
}

public sealed class ReadResponseCache
{
    public const string MaxBytesVariable = "TS_READ_CACHE_MAX_BYTES";
    public const long DefaultMaxBytes = 64L * 1024 * 1024;
    public const int MaxEntryBytes = 256 * 1024;
    public const int MaxQueryKeyLength = 4096;
    public const int MaxRawRequestBytes = 32 * 1024;
    public const string DefaultContentType = "application/json; charset=utf-8";

    private const int EntryOverheadBytes = 216;

    private readonly struct ClockItem
    {
        public bool IsRaw { get; }

        public ReadCacheKey Key { get; }

        public RawReadCacheKey RawKey { get; }

        public ClockItem(in ReadCacheKey key)
        {
            IsRaw = false;
            Key = key;
            RawKey = default;
        }

        public ClockItem(in RawReadCacheKey rawKey)
        {
            IsRaw = true;
            Key = default;
            RawKey = rawKey;
        }
    }

    private readonly long _maxBytes;
    private readonly int[] _recentReads;
    private readonly ConcurrentDictionary<ReadCacheKey, ReadCacheEntry> _entries = new();
    private readonly ConcurrentDictionary<RawReadCacheKey, ReadCacheEntry> _rawEntries = new();
    private readonly Queue<ClockItem> _clock = new();
    private readonly Lock _writeGate = new();
    private long _currentBytes;

    public ReadResponseCache()
        : this(ReadMaxBytes())
    {
    }

    public ReadResponseCache(long maxBytes)
    {
        _maxBytes = Math.Max(0L, maxBytes);
        var slots = BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(_maxBytes / 1024, 0, 65536));
        _recentReads = slots == 0 ? [] : new int[slots];
        _maxBytes -= slots * sizeof(int);
    }

    private bool SeenRecently(int hash)
    {
        if (_recentReads.Length == 0)
        {
            return true;
        }

        ref var slot = ref _recentReads[hash & (_recentReads.Length - 1)];
        return Interlocked.Exchange(ref slot, hash) == hash;
    }

    public bool IsEnabled => _maxBytes > 0;

    public int Count => _entries.Count + _rawEntries.Count;

    public static long ReadMaxBytes() =>
        long.TryParse(Environment.GetEnvironmentVariable(MaxBytesVariable)?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
            ? Math.Max(0L, bytes)
            : DefaultMaxBytes;

    internal ReadCacheEntry? Lookup(
        in ReadCacheKey key, DocumentEngine engine, bool admitOnFirstRead, out bool admit, out long writeEpoch)
    {
        _entries.TryGetValue(key, out var found);
        admit = false;
        writeEpoch = 0;
        if (found is null && !admitOnFirstRead && !SeenRecently(key.GetHashCode()))
        {
            return null;
        }

        if (!engine.TryGetHotWriteEpoch(key.DatabaseKey, out writeEpoch))
        {
            return null;
        }

        if (found is null || found.WriteEpoch != writeEpoch)
        {
            admit = found is null || admitOnFirstRead || SeenRecently(key.GetHashCode());
            return null;
        }

        if (Volatile.Read(ref found.Accessed) == 0)
        {
            Volatile.Write(ref found.Accessed, 1);
        }

        return found;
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
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.WriteEpoch > writeEpoch)
                {
                    return null;
                }

                Release(existing);
            }
            else
            {
                _clock.Enqueue(new ClockItem(in key));
            }

            created.Owner = this;
            _entries[key] = created;
            _currentBytes += created.EstimatedBytes;
            EvictIfNeeded(created);
        }

        return created;
    }

    internal ReadCacheEntry? LookupRaw(
        ReadCacheKind kind,
        string databaseKey,
        string collection,
        ReadOnlySpan<byte> rawRequestUtf8,
        long currentWriteEpoch,
        out RawReadCacheKey? admission)
    {
        admission = null;
        if (!IsEnabled || rawRequestUtf8.Length > MaxRawRequestBytes)
        {
            return null;
        }

        var key = new RawReadCacheKey(kind, databaseKey, collection, AuthTokenDigest.ComputeBytes(rawRequestUtf8));
        if (!_rawEntries.TryGetValue(key, out var found) || found.WriteEpoch != currentWriteEpoch
            || found.RawRequestUtf8 is not { } expected || !rawRequestUtf8.SequenceEqual(expected))
        {
            if (kind != ReadCacheKind.VectorSearch || SeenRecently(key.GetHashCode()))
            {
                admission = key;
            }

            return null;
        }

        if (Volatile.Read(ref found.Accessed) == 0)
        {
            Volatile.Write(ref found.Accessed, 1);
        }

        return found;
    }

    internal ReadCacheEntry? SetRaw(
        in RawReadCacheKey key,
        ReadOnlySpan<byte> rawRequestUtf8,
        ReadOnlySpan<byte> payload,
        int itemCount,
        long writeEpoch,
        string contentType = DefaultContentType)
    {
        if (!IsEnabled || payload.IsEmpty || payload.Length > MaxEntryBytes || rawRequestUtf8.Length > MaxRawRequestBytes)
        {
            return null;
        }

        var estimatedBytes = payload.Length + rawRequestUtf8.Length + key.EstimatedBytes + EntryOverheadBytes;
        if (estimatedBytes > _maxBytes)
        {
            return null;
        }

        var payloadCopy = payload.ToArray();
        var requestCopy = rawRequestUtf8.ToArray();
        var created = new ReadCacheEntry(payloadCopy, itemCount, writeEpoch, estimatedBytes, contentType, rawRequestUtf8: requestCopy);

        lock (_writeGate)
        {
            if (_rawEntries.TryGetValue(key, out var existing))
            {
                if (existing.WriteEpoch > writeEpoch)
                {
                    return null;
                }

                Release(existing);
            }
            else
            {
                _clock.Enqueue(new ClockItem(in key));
            }

            created.Owner = this;
            _rawEntries[key] = created;
            _currentBytes += created.EstimatedBytes;
            EvictIfNeeded(created);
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

        if (includeLen == 0 && select is not null && !select.Contains(':', StringComparison.Ordinal))
        {
            key = select;
            return true;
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

    public static IResult RawResult(ReadCacheEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry;
    }

    public static IResult CacheableResult(ReadCacheEntry entry, ServerConfig config, string[] tags)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tags);
        return entry.GetOrCreateCacheableResult(config, tags);
    }

    internal void RememberEncoding(ReadCacheEntry entry, ThresholdCompressionKind kind, ReadOnlySpan<byte> bytes)
    {
        var cost = bytes.Length + 32;
        lock (_writeGate)
        {
            if (!ReferenceEquals(entry.Owner, this) || entry.Encoded(kind) is not null || entry.EstimatedBytes + cost > _maxBytes)
            {
                return;
            }

            entry.StoreEncoded(kind, bytes, cost);
            _currentBytes += cost;
            EvictIfNeeded(entry);
        }
    }

    private void Release(ReadCacheEntry entry)
    {
        entry.Owner = null;
        _currentBytes -= entry.EstimatedBytes;
    }

    private void EvictIfNeeded(ReadCacheEntry protectedEntry)
    {
        var firstPass = _clock.Count;
        while (_currentBytes > _maxBytes && _clock.Count > 1)
        {
            var item = _clock.Dequeue();
            var found = item.IsRaw
                ? _rawEntries.TryGetValue(item.RawKey, out var candidate)
                : _entries.TryGetValue(item.Key, out candidate);
            if (!found || candidate is null)
            {
                continue;
            }

            if (ReferenceEquals(candidate, protectedEntry) || (firstPass-- > 0 && Interlocked.Exchange(ref candidate.Accessed, 0) != 0))
            {
                _clock.Enqueue(item);
                continue;
            }

            if (item.IsRaw) { _rawEntries.TryRemove(item.RawKey, out _); }
            else { _entries.TryRemove(item.Key, out _); }
            Release(candidate);
        }
    }

    internal static Task WritePayloadAsync(HttpContext httpContext, ReadCacheEntry entry)
    {
        var payload = entry.Payload;
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = entry.ContentType;
        if (entry.Bookmark is { Length: > 0 } bookmark)
        {
            response.Headers[ReadCacheHeaders.BookmarkHeader] = bookmark;
        }

        return BufferedJsonResponse.WriteAsync(httpContext, payload, entry);
    }

    internal sealed class CacheableCachedReadResult(
        ReadCacheEntry entry,
        int ttlSeconds,
        int swrSeconds,
        string[] tags,
        string cdnCacheControl,
        string formattedEtag,
        string joinedTags) : IResult
    {
        public bool Matches(int ttl, int swr, string[] requestedTags) =>
            ttlSeconds == ttl && swrSeconds == swr && ReferenceEquals(tags, requestedTags);

        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var response = httpContext.Response;
            ReadCacheHeaders.ApplyPreformattedCacheableRead(response, cdnCacheControl, formattedEtag, joinedTags);
            if (ReadCacheHeaders.MatchesIfNoneMatch(httpContext.Request, formattedEtag))
            {
                BufferedJsonResponse.NotModified(response, entry.Payload.Length);
                return Task.CompletedTask;
            }

            return WritePayloadAsync(httpContext, entry);
        }
    }
}
