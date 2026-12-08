using System.Collections.Concurrent;

namespace TerraScale.Server.Infrastructure;

internal sealed class OrdinalPairComparer : IEqualityComparer<(string First, string Second)>
{
    public static readonly OrdinalPairComparer Instance = new();

    public bool Equals((string First, string Second) x, (string First, string Second) y) =>
        string.Equals(x.First, y.First, StringComparison.Ordinal)
        && string.Equals(x.Second, y.Second, StringComparison.Ordinal);

    public int GetHashCode((string First, string Second) obj) =>
        HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(obj.First),
            StringComparer.Ordinal.GetHashCode(obj.Second));
}

internal sealed class EventInvalidatedCache<TKey, TValue>(int maxEntries, IEqualityComparer<TKey> comparer)
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, TValue> _entries = new(comparer);
    private long _epoch;
    private int _adds;
    private int _removes;

    public long CaptureEpoch() => Interlocked.Read(ref _epoch);

    public bool TryGet(TKey key, out TValue value) => _entries.TryGetValue(key, out value!);

    public bool Set(TKey key, TValue value, long epoch)
    {
        if (Volatile.Read(ref _epoch) != epoch)
        {
            return false;
        }

        if (AddOrUpdateEntry(key, value))
        {
            if (Interlocked.Increment(ref _adds) - Volatile.Read(ref _removes) > maxEntries)
            {
                Clear();
                return false;
            }
        }

        Thread.MemoryBarrier();
        if (Volatile.Read(ref _epoch) != epoch)
        {
            Remove(key);
            return false;
        }

        return true;
    }

    private bool AddOrUpdateEntry(TKey key, TValue value)
    {
        while (true)
        {
            if (_entries.TryAdd(key, value))
            {
                return true;
            }

            if (_entries.TryGetValue(key, out var existing) && _entries.TryUpdate(key, value, existing))
            {
                return false;
            }
        }
    }

    public void Invalidate(TKey key)
    {
        Interlocked.Increment(ref _epoch);
        Remove(key);
    }

    public void InvalidateWhere(Func<TValue, bool> predicate)
    {
        Interlocked.Increment(ref _epoch);
        foreach (var pair in _entries)
        {
            if (predicate(pair.Value))
            {
                Remove(pair.Key);
            }
        }
    }

    public void Clear()
    {
        Interlocked.Increment(ref _epoch);
        _entries.Clear();
        Volatile.Write(ref _adds, 0);
        Volatile.Write(ref _removes, 0);
    }

    private void Remove(TKey key)
    {
        if (_entries.TryRemove(key, out _))
        {
            Interlocked.Increment(ref _removes);
        }
    }
}
