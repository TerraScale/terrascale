using System.Collections.Concurrent;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Assets;

internal sealed class AppAssetIndex(IReadOnlyList<AppAssetEntry> entries)
{
    private readonly Dictionary<string, AppAssetEntry> _byPath = BuildMap(entries);

    public long EstimatedBytes { get; } = EstimateBytes(entries);
    public int Count => _byPath.Count;

    public bool TryGet(string path, out AppAssetEntry? entry) => _byPath.TryGetValue(path, out entry);

    private static Dictionary<string, AppAssetEntry> BuildMap(IReadOnlyList<AppAssetEntry> entries)
    {
        var map = new Dictionary<string, AppAssetEntry>(entries.Count, StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            map[entries[i].Path] = entries[i];
        }

        return map;
    }

    private static long EstimateBytes(IReadOnlyList<AppAssetEntry> entries)
    {
        long total = 64 + entries.Count * 24L;
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            total += 192 + (e.Path.Length + e.Sha256.Length + e.ContentType.Length) * 2L;
        }

        return total;
    }
}

internal readonly union AppAssetIndexLookup(AppAssetIndex, HostingError);
internal readonly union AppAssetHistoryLookup(IReadOnlyList<AppReleaseRecord>, HostingError);

internal sealed class AppAssetIndexCache : IDisposable
{
    private readonly IAppBlobs _blobs;
    private readonly AppReleaseStore? _releaseStore;
    private readonly IDisposable? _releaseSubscription;
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly int _maxHistoryEntries;

    private readonly Lock _indexLock = new();
    private readonly Dictionary<string, LinkedListNode<IndexCacheEntry>> _indexes = new(StringComparer.Ordinal);
    private readonly LinkedList<IndexCacheEntry> _indexLru = new();
    private readonly ConcurrentDictionary<string, GateSlot> _indexGates = new(StringComparer.Ordinal);
    private long _indexBytes;

    private readonly Lock _historyLock = new();
    private readonly Dictionary<string, LinkedListNode<HistoryCacheEntry>> _histories = new(StringComparer.Ordinal);
    private readonly LinkedList<HistoryCacheEntry> _historyLru = new();
    private readonly ConcurrentDictionary<string, GateSlot> _historyGates = new(StringComparer.Ordinal);
    private long _historyGeneration;

    private int _disposed;

    public AppAssetIndexCache(
        IAppBlobs blobs,
        AppAssetOptions options,
        AppReleaseStore? releaseStore = null,
        AppReleaseCache? releaseCache = null)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(options);
        _blobs = blobs;
        _releaseStore = releaseStore;
        _maxEntries = Math.Max(1, options.MaxIndexCacheEntries);
        _maxBytes = Math.Max(1024, options.MaxIndexCacheBytes);
        _maxHistoryEntries = Math.Max(1, options.MaxHistoryCacheEntries);
        _releaseSubscription = releaseCache?.Subscribe(OnReleaseChanged);
    }

    public int CachedIndexCount
    {
        get
        {
            lock (_indexLock)
            {
                return _indexes.Count;
            }
        }
    }

    public long CachedIndexBytes
    {
        get
        {
            lock (_indexLock)
            {
                return _indexBytes;
            }
        }
    }

    public async ValueTask<AppAssetIndexLookup> GetIndexAsync(
        AppKey key,
        string assetIndexSha256,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{key.Id}:{assetIndexSha256}";
        if (TryGetCachedIndex(cacheKey, out var cached))
        {
            return cached!;
        }

        var slot = AcquireGate(_indexGates, cacheKey);
        try
        {
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TryGetCachedIndex(cacheKey, out cached))
                {
                    return cached!;
                }

                var opened = await _blobs.OpenAsync(key, assetIndexSha256, 0, null, cancellationToken).ConfigureAwait(false);
                return opened switch
                {
                    HostingError error => error,
                    AppBlobContent content => await LoadIndexAsync(cacheKey, assetIndexSha256, content, cancellationToken).ConfigureAwait(false),
                };
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            ReleaseGate(_indexGates, cacheKey, slot);
        }
    }

    private async ValueTask<AppAssetIndexLookup> LoadIndexAsync(
        string cacheKey,
        string assetIndexSha256,
        AppBlobContent content,
        CancellationToken cancellationToken)
    {
        await using (content.ConfigureAwait(false))
        {
            if (content.Bytes is < 0 or > AppReleaseLimits.MaxAssetIndexBytes)
            {
                return HostingError.Storage();
            }

            var capacity = content.Bytes > 0 ? (int)Math.Min(content.Bytes, AppReleaseLimits.MaxAssetIndexBytes) : 256;
            using var buffer = new MemoryStream(capacity);
            await using var bounded = new BoundedReadStream(content.Content, AppReleaseLimits.MaxAssetIndexBytes, leaveOpen: true);
            await bounded.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (bounded.Exceeded)
            {
                return HostingError.Storage();
            }

            var span = buffer.TryGetBuffer(out var seg)
                ? seg.AsSpan()
                : buffer.ToArray().AsSpan();
            var parsed = AppReleaseDigest.DeserializeAssetIndex(span, assetIndexSha256);
            return parsed switch
            {
                IReadOnlyList<AppAssetEntry> entries => StoreIndex(cacheKey, new AppAssetIndex(entries)),
                HostingError parseError => parseError,
            };
        }
    }

    public async ValueTask<AppAssetHistoryLookup> GetReleasesAsync(AppKey key, CancellationToken cancellationToken)
    {
        if (_releaseStore is null)
        {
            return Array.Empty<AppReleaseRecord>();
        }

        if (TryGetCachedHistory(key.Id, out var cached))
        {
            return cached!;
        }

        var slot = AcquireGate(_historyGates, key.Id);
        try
        {
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TryGetCachedHistory(key.Id, out cached))
                {
                    return cached!;
                }

                var gen = Volatile.Read(ref _historyGeneration);
                var result = await _releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
                return result switch
                {
                    AppReleaseAppRecord record => StoreHistory(key.Id, gen, record.Releases),
                    HostingError { Status: 404 } => StoreHistory(key.Id, gen, Array.Empty<AppReleaseRecord>()),
                    HostingError error => error,
                };
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            ReleaseGate(_historyGates, key.Id, slot);
        }
    }

    public void InvalidateApp(AppKey key)
    {
        lock (_historyLock)
        {
            _historyGeneration++;
            if (_histories.Remove(key.Id, out var node))
            {
                _historyLru.Remove(node);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _releaseSubscription?.Dispose();
        lock (_indexLock)
        {
            _indexes.Clear();
            _indexLru.Clear();
            _indexBytes = 0;
        }

        lock (_historyLock)
        {
            _histories.Clear();
            _historyLru.Clear();
        }
    }

    private void OnReleaseChanged(AppReleaseChanged change) => InvalidateApp(change.Key);

    private bool TryGetCachedIndex(string cacheKey, out AppAssetIndex? index)
    {
        lock (_indexLock)
        {
            if (_indexes.TryGetValue(cacheKey, out var node))
            {
                _indexLru.Remove(node);
                _indexLru.AddFirst(node);
                index = node.Value.Index;
                return true;
            }
        }

        index = null;
        return false;
    }

    private AppAssetIndex StoreIndex(string cacheKey, AppAssetIndex index)
    {
        if (index.EstimatedBytes > _maxBytes)
        {
            return index;
        }

        lock (_indexLock)
        {
            if (_indexes.TryGetValue(cacheKey, out var existing))
            {
                _indexLru.Remove(existing);
                _indexBytes -= existing.Value.Index.EstimatedBytes;
                existing.Value.Index = index;
                _indexBytes += index.EstimatedBytes;
                _indexLru.AddFirst(existing);
            }
            else
            {
                var node = new LinkedListNode<IndexCacheEntry>(new IndexCacheEntry(cacheKey, index));
                _indexes[cacheKey] = node;
                _indexLru.AddFirst(node);
                _indexBytes += index.EstimatedBytes;
            }

            while ((_indexes.Count > _maxEntries || _indexBytes > _maxBytes) && _indexLru.Last is { } oldest)
            {
                _indexLru.RemoveLast();
                _indexes.Remove(oldest.Value.Key);
                _indexBytes -= oldest.Value.Index.EstimatedBytes;
            }
        }

        return index;
    }

    private bool TryGetCachedHistory(string appId, out IReadOnlyList<AppReleaseRecord>? releases)
    {
        lock (_historyLock)
        {
            if (_histories.TryGetValue(appId, out var node))
            {
                _historyLru.Remove(node);
                _historyLru.AddFirst(node);
                releases = node.Value.Releases;
                return true;
            }
        }

        releases = null;
        return false;
    }

    private IReadOnlyList<AppReleaseRecord> StoreHistory(string appId, long observedGeneration, IReadOnlyList<AppReleaseRecord> releases)
    {
        lock (_historyLock)
        {
            if (_historyGeneration != observedGeneration)
            {
                return releases;
            }

            if (_histories.TryGetValue(appId, out var existing))
            {
                _historyLru.Remove(existing);
                existing.Value.Releases = releases;
                _historyLru.AddFirst(existing);
            }
            else
            {
                var node = new LinkedListNode<HistoryCacheEntry>(new HistoryCacheEntry(appId, releases));
                _histories[appId] = node;
                _historyLru.AddFirst(node);
            }

            while (_histories.Count > _maxHistoryEntries && _historyLru.Last is { } oldest)
            {
                _historyLru.RemoveLast();
                _histories.Remove(oldest.Value.AppId);
            }
        }

        return releases;
    }

    private static GateSlot AcquireGate(ConcurrentDictionary<string, GateSlot> gates, string key)
    {
        while (true)
        {
            var slot = gates.GetOrAdd(key, static _ => new GateSlot());
            if (slot.TryRetain())
            {
                return slot;
            }

            gates.TryRemove(new KeyValuePair<string, GateSlot>(key, slot));
        }
    }

    private static void ReleaseGate(ConcurrentDictionary<string, GateSlot> gates, string key, GateSlot slot)
    {
        if (slot.Release())
        {
            gates.TryRemove(new KeyValuePair<string, GateSlot>(key, slot));
        }
    }

    private sealed class IndexCacheEntry(string key, AppAssetIndex index)
    {
        public string Key { get; } = key;
        public AppAssetIndex Index { get; set; } = index;
    }

    private sealed class HistoryCacheEntry(string appId, IReadOnlyList<AppReleaseRecord> releases)
    {
        public string AppId { get; } = appId;
        public IReadOnlyList<AppReleaseRecord> Releases { get; set; } = releases;
    }

    private sealed class GateSlot : IDisposable
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        private int _refs;

        public void Dispose() => Gate.Dispose();

        public bool TryRetain()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refs);
                if (current < 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public bool Release()
        {
            var remaining = Interlocked.Decrement(ref _refs);
            if (remaining == 0 && Interlocked.CompareExchange(ref _refs, -1, 0) == 0)
            {
                return true;
            }

            return false;
        }
    }
}
