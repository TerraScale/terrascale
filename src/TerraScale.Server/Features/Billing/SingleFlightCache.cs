namespace TerraScale.Server.Features.Billing;

public sealed class SingleFlightCache<T>(TimeProvider timeProvider, TimeSpan ttl, int capacity, Func<T, bool> cacheable)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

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
                if (found is null)
                {
                    MakeRoom(now);
                }

                found = new Entry(RunAsync(compute));
                _entries[key] = found;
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

    private void MakeRoom(DateTimeOffset now)
    {
        if (_entries.Count < capacity)
        {
            return;
        }

        string? oldestKey = null;
        var oldest = DateTimeOffset.MaxValue;
        List<string>? expired = null;
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                (expired ??= []).Add(key);
            }
            else if (entry.ExpiresAt < oldest)
            {
                oldest = entry.ExpiresAt;
                oldestKey = key;
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _entries.Remove(key);
            }
        }
        else if (oldestKey is not null)
        {
            _entries.Remove(oldestKey);
        }
    }
}
