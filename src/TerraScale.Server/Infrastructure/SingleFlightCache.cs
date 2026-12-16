using System.Collections.Concurrent;

namespace TerraScale.Server.Infrastructure;

internal sealed class SingleFlightCache<TKey, TValue>(
    TimeProvider clock,
    TimeSpan ttl,
    int capacity,
    Func<TValue, bool> cacheable,
    TimeSpan? staleFor = null)
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();
    private readonly Queue<KeyValuePair<TKey, Entry>> _completed = new();
    private readonly Lock _gate = new();
    private readonly long _lifetime = (long)(ttl.TotalSeconds * clock.TimestampFrequency);
    private readonly long _staleLifetime = (long)(Math.Max(ttl.TotalSeconds, (staleFor ?? ttl).TotalSeconds) * clock.TimestampFrequency);

    private sealed class Entry
    {
        public readonly TaskCompletionSource<TValue> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long FreshUntil = long.MaxValue;
        public long StaleUntil = long.MaxValue;
        public int Refreshing;
    }

    public bool TryGetFresh(TKey key, out TValue value)
    {
        if (_entries.TryGetValue(key, out var current)
            && clock.GetTimestamp() < Volatile.Read(ref current.FreshUntil)
            && current.Result.Task.IsCompletedSuccessfully)
        {
            value = current.Result.Task.Result;
            return true;
        }

        value = default!;
        return false;
    }

    public Task<TValue> GetOrStart<TState>(TKey key, TState state, Func<TState, TKey, ValueTask<TValue>> compute)
    {
        while (true)
        {
            var found = _entries.TryGetValue(key, out var current);
            if (found)
            {
                var now = clock.GetTimestamp();
                if (now < Volatile.Read(ref current!.FreshUntil))
                {
                    return current.Result.Task;
                }

                if (now < Volatile.Read(ref current.StaleUntil))
                {
                    if (Interlocked.CompareExchange(ref current.Refreshing, 1, 0) == 0)
                    {
                        _ = RefreshAsync(key, current, state, compute);
                    }

                    return current.Result.Task;
                }
            }

            var entry = new Entry();
            if (found ? !_entries.TryUpdate(key, entry, current!) : !_entries.TryAdd(key, entry))
            {
                continue;
            }

            _ = CompleteAsync(key, entry, state, compute);
            return entry.Result.Task;
        }
    }

    private async Task CompleteAsync<TState>(TKey key, Entry entry, TState state, Func<TState, TKey, ValueTask<TValue>> compute)
    {
        var pair = new KeyValuePair<TKey, Entry>(key, entry);
        try
        {
            var result = await compute(state, key);
            if (cacheable(result))
            {
                RecordCompleted(pair);
            }
            else
            {
                _entries.TryRemove(pair);
            }

            entry.Result.SetResult(result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _entries.TryRemove(pair);
            entry.Result.SetException(ex);
        }
    }

    private async Task RefreshAsync<TState>(TKey key, Entry previous, TState state, Func<TState, TKey, ValueTask<TValue>> compute)
    {
        try
        {
            var result = await compute(state, key);
            if (!cacheable(result))
            {
                Volatile.Write(ref previous.Refreshing, 0);
                return;
            }

            var fresh = new Entry();
            fresh.Result.SetResult(result);
            var pair = new KeyValuePair<TKey, Entry>(key, fresh);
            RecordCompleted(pair);
            if (!_entries.TryUpdate(key, fresh, previous))
            {
                _entries.TryRemove(pair);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Volatile.Write(ref previous.Refreshing, 0);
        }
    }

    private void RecordCompleted(KeyValuePair<TKey, Entry> pair)
    {
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            while (_completed.TryPeek(out var head) && (_completed.Count >= capacity || Volatile.Read(ref head.Value.StaleUntil) <= now))
            {
                _entries.TryRemove(_completed.Dequeue());
            }

            Volatile.Write(ref pair.Value.FreshUntil, now + _lifetime);
            Volatile.Write(ref pair.Value.StaleUntil, now + _staleLifetime);
            _completed.Enqueue(pair);
        }
    }
}
