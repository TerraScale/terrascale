using System.Collections.Concurrent;

namespace TerraScale.Server.Infrastructure;

internal sealed class SingleFlightCache<TKey, TValue>(TimeProvider clock, TimeSpan ttl, int capacity, Func<TValue, bool> cacheable)
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();
    private readonly Queue<KeyValuePair<TKey, Entry>> _completed = new();
    private readonly Lock _gate = new();
    private readonly long _lifetime = (long)(ttl.TotalSeconds * clock.TimestampFrequency);

    private sealed class Entry
    {
        public readonly TaskCompletionSource<TValue> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long ExpiresAt = long.MaxValue;
    }

    public Task<TValue> GetOrStart<TState>(TKey key, TState state, Func<TState, TKey, ValueTask<TValue>> compute)
    {
        while (true)
        {
            var found = _entries.TryGetValue(key, out var current);
            if (found && clock.GetTimestamp() < Volatile.Read(ref current!.ExpiresAt))
            {
                return current.Result.Task;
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
                lock (_gate)
                {
                    var now = clock.GetTimestamp();
                    while (_completed.TryPeek(out var head) && (_completed.Count >= capacity || head.Value.ExpiresAt <= now))
                    {
                        _entries.TryRemove(_completed.Dequeue());
                    }

                    Volatile.Write(ref entry.ExpiresAt, now + _lifetime);
                    _completed.Enqueue(pair);
                }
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
}
