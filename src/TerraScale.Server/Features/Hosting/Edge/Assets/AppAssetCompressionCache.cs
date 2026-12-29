using System.Collections.Concurrent;
using System.IO.Compression;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Assets;

internal sealed class AppAssetCompressionLease : IDisposable
{
    private readonly AppAssetCompressionCache? _owner;
    private readonly AppAssetCompressionCache.CacheEntry? _entry;
    private int _disposed;

    internal AppAssetCompressionLease(AppAssetCompressionCache owner, AppAssetCompressionCache.CacheEntry entry)
    {
        _owner = owner;
        _entry = entry;
    }

    public string FilePath => _entry!.Path;
    public long Bytes => _entry!.Bytes;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _owner is not null && _entry is not null)
        {
            _owner.ReleaseLease(_entry);
        }
    }
}

internal sealed class AppAssetCompressionCache : IDisposable
{
    private readonly string _directory;
    private readonly bool _ownsDirectory;
    private readonly long _maxBytes;
    private readonly int _maxEntries;
    private readonly int _minCompressBytes;
    private readonly long _maxCompressBytes;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly ConcurrentDictionary<string, GateSlot> _gates = new(StringComparer.Ordinal);
    private long _totalBytes;
    private int _disposed;

    public AppAssetCompressionCache(AppAssetOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.CacheDirectory))
        {
            _directory = Path.Combine(Path.GetTempPath(), "terrascale-asset-cache-" + Guid.NewGuid().ToString("N"));
            _ownsDirectory = true;
        }
        else
        {
            _directory = Path.GetFullPath(options.CacheDirectory);
            _ownsDirectory = false;
        }

        _maxBytes = Math.Max(1024, options.MaxDiskCacheBytes);
        _maxEntries = Math.Max(1, options.MaxDiskCacheEntries);
        _minCompressBytes = Math.Max(0, options.MinCompressBytes);
        _maxCompressBytes = Math.Max(0, options.MaxCompressBytes);
        Directory.CreateDirectory(_directory);
    }

    public string DirectoryPath => _directory;

    public long CachedBytes
    {
        get
        {
            lock (_lock)
            {
                return _totalBytes;
            }
        }
    }

    public int CachedEntries
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    public bool CanCompress(string contentType, long bytes) =>
        bytes >= _minCompressBytes
        && bytes <= _maxCompressBytes
        && AppAssetContentTypes.IsCompressible(contentType);

    public bool TryAcquire(AppKey key, string sha256, AppAssetEncoding encoding, out AppAssetCompressionLease? lease, out bool knownIncompressible)
    {
        lease = null;
        knownIncompressible = false;
        if (encoding == AppAssetEncoding.Identity)
        {
            return false;
        }

        var cacheKey = CacheKey(key, sha256, encoding);
        lock (_lock)
        {
            if (!_entries.TryGetValue(cacheKey, out var node))
            {
                return false;
            }

            var entry = node.Value;
            if (!entry.Incompressible && !File.Exists(entry.Path))
            {
                _lru.Remove(node);
                _entries.Remove(cacheKey);
                _totalBytes -= entry.Bytes;
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            if (entry.Incompressible)
            {
                knownIncompressible = true;
                return false;
            }

            entry.ActiveReaders++;
            lease = new AppAssetCompressionLease(this, entry);
            return true;
        }
    }

    public async ValueTask<AppAssetCompressionLease?> GetOrCreateAsync(
        AppKey key,
        string sha256,
        long originalBytes,
        AppAssetEncoding encoding,
        Func<CancellationToken, ValueTask<Stream?>> openVerifiedSource,
        CancellationToken cancellationToken)
    {
        if (encoding == AppAssetEncoding.Identity || originalBytes < _minCompressBytes || originalBytes > _maxCompressBytes)
        {
            return null;
        }

        if (TryAcquire(key, sha256, encoding, out var existingLease, out var incompressible))
        {
            return existingLease;
        }

        if (incompressible)
        {
            return null;
        }

        var cacheKey = CacheKey(key, sha256, encoding);
        var slot = AcquireGate(cacheKey);
        try
        {
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TryAcquire(key, sha256, encoding, out existingLease, out incompressible))
                {
                    return existingLease;
                }

                if (incompressible)
                {
                    return null;
                }

                await using var source = await openVerifiedSource(cancellationToken).ConfigureAwait(false);
                if (source is null)
                {
                    return null;
                }

                return await CompressAndStoreAsync(cacheKey, originalBytes, encoding, source, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            ReleaseGate(cacheKey, slot);
        }
    }

    internal void ReleaseLease(CacheEntry entry)
    {
        var shouldDelete = false;
        lock (_lock)
        {
            entry.ActiveReaders--;
            if (entry.Evicted && entry.ActiveReaders == 0 && !entry.Incompressible)
            {
                shouldDelete = true;
            }
        }

        if (shouldDelete)
        {
            TryDeleteFile(entry.Path);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<string> paths = [];
        lock (_lock)
        {
            foreach (var node in _entries.Values)
            {
                node.Value.Evicted = true;
                if (!node.Value.Incompressible)
                {
                    paths.Add(node.Value.Path);
                }
            }

            _entries.Clear();
            _lru.Clear();
            _totalBytes = 0;
        }

        foreach (var path in paths)
        {
            TryDeleteFile(path);
        }

        if (_ownsDirectory)
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private async ValueTask<AppAssetCompressionLease?> CompressAndStoreAsync(
        string cacheKey,
        long originalBytes,
        AppAssetEncoding encoding,
        Stream source,
        CancellationToken cancellationToken)
    {
        var ext = encoding == AppAssetEncoding.Brotli ? ".br" : ".gz";
        var finalName = $"{cacheKey}{ext}";
        var finalPath = Path.Combine(_directory, finalName);
        var tempPath = Path.Combine(_directory, $"{finalName}.{Guid.NewGuid():N}.tmp");

        try
        {
            long compressedLength;
            await using (var file = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous))
            {
                if (encoding == AppAssetEncoding.Brotli)
                {
                    await using var brotli = new BrotliStream(file, CompressionLevel.Optimal, leaveOpen: true);
                    await source.CopyToAsync(brotli, 64 * 1024, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await using var gzip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true);
                    await source.CopyToAsync(gzip, 64 * 1024, cancellationToken).ConfigureAwait(false);
                }

                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                compressedLength = file.Length;
            }

            if (compressedLength >= originalBytes || compressedLength > _maxBytes)
            {
                TryDeleteFile(tempPath);
                StoreIncompressible(cacheKey);
                return null;
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return StoreAndLease(cacheKey, finalPath, compressedLength);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private void StoreIncompressible(string cacheKey)
    {
        List<string> toDelete = [];
        lock (_lock)
        {
            if (_entries.TryGetValue(cacheKey, out var existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            var entry = new CacheEntry(cacheKey, string.Empty, 0, incompressible: true);
            var node = new LinkedListNode<CacheEntry>(entry);
            _entries[cacheKey] = node;
            _lru.AddFirst(node);
            EvictLocked(toDelete);
        }

        DeleteAll(toDelete);
    }

    private AppAssetCompressionLease StoreAndLease(string cacheKey, string finalPath, long bytes)
    {
        List<string> toDelete = [];
        AppAssetCompressionLease lease;
        lock (_lock)
        {
            if (_entries.TryGetValue(cacheKey, out var existing))
            {
                _lru.Remove(existing);
                existing.Value.Evicted = true;
                _totalBytes -= existing.Value.Bytes;
            }

            var entry = new CacheEntry(cacheKey, finalPath, bytes, incompressible: false)
            {
                ActiveReaders = 1,
            };
            var node = new LinkedListNode<CacheEntry>(entry);
            _entries[cacheKey] = node;
            _lru.AddFirst(node);
            _totalBytes += bytes;
            lease = new AppAssetCompressionLease(this, entry);
            EvictLocked(toDelete);
        }

        DeleteAll(toDelete);
        return lease;
    }

    private void EvictLocked(List<string> toDelete)
    {
        while ((_entries.Count > _maxEntries || _totalBytes > _maxBytes) && _lru.Last is { } oldest)
        {
            var entry = oldest.Value;
            if (entry.ActiveReaders > 0)
            {
                if (_lru.Count <= 1)
                {
                    break;
                }

                var current = oldest.Previous;
                while (current is not null && current.Value.ActiveReaders > 0)
                {
                    current = current.Previous;
                }

                if (current is null)
                {
                    break;
                }

                oldest = current;
                entry = oldest.Value;
            }

            _lru.Remove(oldest);
            _entries.Remove(entry.Key);
            entry.Evicted = true;
            _totalBytes -= entry.Bytes;
            if (!entry.Incompressible)
            {
                toDelete.Add(entry.Path);
            }
        }
    }

    private static string CacheKey(AppKey key, string sha256, AppAssetEncoding encoding) =>
        $"{key.Id}_{sha256}_{(encoding == AppAssetEncoding.Brotli ? "br" : "gz")}";

    private static void DeleteAll(List<string> paths)
    {
        for (var i = 0; i < paths.Count; i++)
        {
            TryDeleteFile(paths[i]);
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private GateSlot AcquireGate(string key)
    {
        while (true)
        {
            var slot = _gates.GetOrAdd(key, static _ => new GateSlot());
            if (slot.TryRetain())
            {
                return slot;
            }

            _gates.TryRemove(new KeyValuePair<string, GateSlot>(key, slot));
        }
    }

    private void ReleaseGate(string key, GateSlot slot)
    {
        if (slot.Release())
        {
            _gates.TryRemove(new KeyValuePair<string, GateSlot>(key, slot));
        }
    }

    internal sealed class CacheEntry(string key, string path, long bytes, bool incompressible)
    {
        public string Key { get; } = key;
        public string Path { get; } = path;
        public long Bytes { get; } = bytes;
        public bool Incompressible { get; } = incompressible;
        public int ActiveReaders;
        public bool Evicted;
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
            return remaining == 0 && Interlocked.CompareExchange(ref _refs, -1, 0) == 0;
        }
    }
}
