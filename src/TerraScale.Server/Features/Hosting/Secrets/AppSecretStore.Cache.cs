using System.Security.Cryptography;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Secrets;

public sealed partial class AppSecretStore
{
    public int CachedCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _cache.Count;
            }
        }
    }

    public void EvictExpired()
    {
        var now = _time.GetUtcNow();
        lock (_cacheLock)
        {
            EvictExpiredLocked(now);
        }
    }

    private bool TryGetCached(CacheKey key, AppSecretKind kind, out byte[] copy)
    {
        var now = _time.GetUtcNow();
        lock (_cacheLock)
        {
            if (_disposed)
            {
                copy = [];
                return false;
            }

            if (_cache.TryGetValue(key, out var entry))
            {
                if (entry.ExpiresAt <= now || entry.Kind != kind)
                {
                    RemoveEntryLocked(key, entry);
                    copy = [];
                    return false;
                }

                _lru.Remove(entry.Node);
                _lru.AddLast(entry.Node);
                copy = entry.Value.ToArray();
                return true;
            }

            copy = [];
            return false;
        }
    }

    private void StoreCached(CacheKey key, AppSecretKind kind, byte[] value)
    {
        var now = _time.GetUtcNow();
        lock (_cacheLock)
        {
            if (_disposed)
            {
                CryptographicOperations.ZeroMemory(value);
                return;
            }

            EvictExpiredLocked(now);
            if (_activeByDocId.TryGetValue(key.DocId, out var previousKey) && previousKey != key)
            {
                if (_cache.TryGetValue(previousKey, out var previousEntry))
                {
                    RemoveEntryLocked(previousKey, previousEntry);
                }
                else
                {
                    _activeByDocId.Remove(key.DocId);
                }
            }

            if (_cache.TryGetValue(key, out var existing))
            {
                RemoveEntryLocked(key, existing);
            }

            while (_cache.Count >= _maxCacheEntries && _lru.First is { } oldest)
            {
                if (_cache.TryGetValue(oldest.Value, out var evicted))
                {
                    RemoveEntryLocked(oldest.Value, evicted);
                }
                else
                {
                    _lru.RemoveFirst();
                }
            }

            var node = _lru.AddLast(key);
            var entry = new CacheEntry(kind, value, now + _cacheTtl, node);
            _cache[key] = entry;
            _activeByDocId[key.DocId] = key;
        }
    }

    private void EvictByDocId(string docId)
    {
        lock (_cacheLock)
        {
            if (_activeByDocId.TryGetValue(docId, out var key) && _cache.TryGetValue(key, out var entry))
            {
                RemoveEntryLocked(key, entry);
                return;
            }

            _activeByDocId.Remove(docId);
            List<CacheKey>? matches = null;
            foreach (var candidate in _cache.Keys)
            {
                if (string.Equals(candidate.DocId, docId, StringComparison.Ordinal))
                {
                    matches ??= [];
                    matches.Add(candidate);
                }
            }

            if (matches is not null)
            {
                foreach (var match in matches)
                {
                    if (_cache.TryGetValue(match, out var stale))
                    {
                        RemoveEntryLocked(match, stale);
                    }
                }
            }
        }
    }

    private void EvictExpiredLocked(DateTimeOffset now)
    {
        var node = _lru.First;
        while (node is not null)
        {
            var next = node.Next;
            if (_cache.TryGetValue(node.Value, out var entry) && entry.ExpiresAt <= now)
            {
                RemoveEntryLocked(node.Value, entry);
            }

            node = next;
        }
    }

    private void RemoveEntryLocked(CacheKey key, CacheEntry entry)
    {
        _cache.Remove(key);
        _lru.Remove(entry.Node);
        if (_activeByDocId.TryGetValue(key.DocId, out var active) && active == key)
        {
            _activeByDocId.Remove(key.DocId);
        }

        CryptographicOperations.ZeroMemory(entry.Value);
    }

    private void ClearCache()
    {
        lock (_cacheLock)
        {
            ClearCacheLocked();
        }
    }

    private void ClearCacheLocked()
    {
        foreach (var entry in _cache.Values)
        {
            CryptographicOperations.ZeroMemory(entry.Value);
        }

        _cache.Clear();
        _activeByDocId.Clear();
        _lru.Clear();
    }

    private void OnBatch(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        var entries = batch.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (batch.SeqsChangingOtherRows.Contains(entry.Seq))
            {
                ClearCache();
                return;
            }

            if (string.Equals(entry.Collection, Collection, StringComparison.Ordinal))
            {
                if (entry.DocId is { Length: > 0 } docId)
                {
                    EvictByDocId(docId);
                }
                else
                {
                    ClearCache();
                    return;
                }
            }
            else if (entry.Kind == OpLogKinds.DocumentDelete
                && (string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal)
                    || string.Equals(entry.Collection, "projects", StringComparison.Ordinal)))
            {
                ClearCache();
                return;
            }
            else if (entry.Kind == OpLogKinds.CollectionDrop
                && string.Equals(entry.Collection, Collection, StringComparison.Ordinal))
            {
                ClearCache();
                return;
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            ClearCache();
        }
    }

    private void OnDeleted(DatabaseDeletedEvent deleted)
    {
        if (string.Equals(deleted.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            ClearCache();
        }
    }

    private readonly record struct CacheKey(string DocId, long Version);

    private sealed class CacheEntry(AppSecretKind kind, byte[] value, DateTimeOffset expiresAt, LinkedListNode<CacheKey> node)
    {
        public AppSecretKind Kind { get; } = kind;
        public byte[] Value { get; } = value;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public LinkedListNode<CacheKey> Node { get; } = node;
    }
}
