using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Identity;

public sealed partial class AppTenants
{
    private bool TryGetCached(CacheKey key, long epoch, out AppTenant? tenant)
    {
        var now = _time.GetTimestamp();
        lock (_lock)
        {
            SyncEpochLocked(epoch);
            if (_positive.TryGetValue(key, out var hit))
            {
                if (now < hit.Expires)
                {
                    tenant = hit.Tenant;
                    return true;
                }

                _positive.Remove(key);
            }

            if (_negative.TryGetValue(key, out var miss))
            {
                if (now < miss.Expires)
                {
                    tenant = null;
                    return true;
                }

                _negative.Remove(key);
            }
        }

        tenant = null;
        return false;
    }

    private bool TryGetDomainCached(DomainCacheKey key, long epoch, out DomainCacheEntry entry)
    {
        var now = _time.GetTimestamp();
        lock (_lock)
        {
            SyncEpochLocked(epoch);
            if (_domains.TryGetValue(key, out var hit))
            {
                if (now < hit.Expires)
                {
                    entry = hit;
                    return true;
                }

                _domains.Remove(key);
            }
        }

        entry = default;
        return false;
    }

    private void Store(CacheKey key, AppTenant? tenant, long epoch)
    {
        if (Volatile.Read(ref _epoch) != epoch)
        {
            return;
        }

        var now = _time.GetTimestamp();
        var lifetime = tenant is null ? NegativeLifetime : PositiveLifetime;
        var expires = now + (long)(lifetime.TotalSeconds * _time.TimestampFrequency);
        lock (_lock)
        {
            if (Volatile.Read(ref _epoch) != epoch)
            {
                return;
            }

            SyncEpochLocked(epoch);
            if (tenant is null)
            {
                _positive.Remove(key);
                PutLocked(_negative, _negativeOrder, key, new CacheEntry(null, expires), now, MaxCachedNegativeEntries);
            }
            else
            {
                _negative.Remove(key);
                PutLocked(_positive, _positiveOrder, key, new CacheEntry(tenant, expires), now, MaxCachedEntries);
            }
        }
    }

    private void StoreDomain(DomainCacheKey key, DomainCacheEntry value, long epoch)
    {
        if (Volatile.Read(ref _epoch) != epoch)
        {
            return;
        }

        var now = _time.GetTimestamp();
        var lifetime = value.Kind == DomainLinkKind.Linked ? PositiveLifetime : NegativeLifetime;
        var expires = now + (long)(lifetime.TotalSeconds * _time.TimestampFrequency);
        var entry = value with { Expires = expires };
        lock (_lock)
        {
            if (Volatile.Read(ref _epoch) != epoch)
            {
                return;
            }

            SyncEpochLocked(epoch);
            if (_domains.ContainsKey(key))
            {
                _domains[key] = entry;
                _domainOrder.Enqueue((key, expires));
                return;
            }

            while (_domains.Count >= MaxCachedEntries && _domainOrder.TryDequeue(out var oldest))
            {
                if (_domains.TryGetValue(oldest.Key, out var current) && current.Expires == oldest.Expires)
                {
                    _domains.Remove(oldest.Key);
                }
            }

            if (_domains.Count >= MaxCachedEntries)
            {
                _domains.Clear();
                _domainOrder.Clear();
            }

            _domains[key] = entry;
            _domainOrder.Enqueue((key, expires));
        }
    }

    private void SyncEpochLocked(long epoch)
    {
        if (_cachedEpoch == epoch)
        {
            return;
        }

        _positive.Clear();
        _negative.Clear();
        _positiveOrder.Clear();
        _negativeOrder.Clear();
        _domains.Clear();
        _domainOrder.Clear();
        _cachedEpoch = epoch;
    }

    private static void PutLocked(
        Dictionary<CacheKey, CacheEntry> map,
        Queue<(CacheKey Key, long Expires)> order,
        CacheKey key,
        CacheEntry entry,
        long now,
        int capacity)
    {
        if (map.ContainsKey(key))
        {
            map[key] = entry;
            order.Enqueue((key, entry.Expires));
            return;
        }

        while (map.Count >= capacity && order.TryDequeue(out var oldest))
        {
            if (map.TryGetValue(oldest.Key, out var current) && current.Expires == oldest.Expires)
            {
                map.Remove(oldest.Key);
            }
        }

        if (map.Count >= capacity)
        {
            List<CacheKey>? expired = null;
            foreach (var pair in map)
            {
                if (now >= pair.Value.Expires)
                {
                    (expired ??= []).Add(pair.Key);
                }
            }

            if (expired is not null)
            {
                foreach (var old in expired)
                {
                    map.Remove(old);
                }
            }

            if (map.Count >= capacity)
            {
                map.Clear();
                order.Clear();
            }
        }

        map[key] = entry;
        order.Enqueue((key, entry.Expires));
    }
}
