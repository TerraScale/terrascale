namespace TerraScale.Server.Features.Billing;

public sealed class SingleFlightCache<T>(TimeProvider timeProvider, TimeSpan ttl, int capacity, Func<T, bool> cacheable)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, Entry Entry)> _order = new();

    private sealed class Entry(Task<T> task)
    {
        public Task<T> Task { get; } = task;

        public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.MaxValue;
    }

    public async ValueTask<T> GetAsync(string key, Func<ValueTask<T>> compute, CancellationToken cancellationToken)
    {
        Entry entry;
        var owner = false;
        var now = timeProvider.GetUtcNow();
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var found) || found.ExpiresAt <= now)
            {
                found = new Entry(RunAsync(compute));
                _entries[key] = found;
                _order.Enqueue((key, found));
                Trim(now);
                owner = true;
            }

            entry = found;
        }

        if (owner)
        {
            _ = entry.Task.ContinueWith(
                completed => Settle(key, entry, completed),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return await entry.Task.WaitAsync(cancellationToken);
    }

    private static async Task<T> RunAsync(Func<ValueTask<T>> compute)
    {
        await Task.Yield();
        return await compute();
    }

    private void Settle(string key, Entry entry, Task<T> completed)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            {
                return;
            }

            if (completed.IsCompletedSuccessfully && cacheable(completed.Result))
            {
                entry.ExpiresAt = timeProvider.GetUtcNow() + ttl;
            }
            else
            {
                _entries.Remove(key);
            }
        }
    }

    private void Trim(DateTimeOffset now)
    {
        while (_order.TryPeek(out var head))
        {
            var current = _entries.TryGetValue(head.Key, out var stored) && ReferenceEquals(stored, head.Entry);
            if (current && head.Entry.ExpiresAt > now && _entries.Count <= capacity && _order.Count <= capacity * 2)
            {
                return;
            }

            _order.Dequeue();
            if (current)
            {
                _entries.Remove(head.Key);
            }
        }
    }
}
