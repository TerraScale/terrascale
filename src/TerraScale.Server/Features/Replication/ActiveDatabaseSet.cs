namespace TerraScale.Server.Features.Replication;

public sealed class ActiveDatabaseSet(TimeProvider timeProvider, TimeSpan retention)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _touched = new(StringComparer.Ordinal);
    private readonly HashSet<string> _catchUp = new(StringComparer.Ordinal);

    public TimeSpan Retention { get; } = retention;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _touched.Count;
            }
        }
    }

    public int PendingCatchUp
    {
        get
        {
            lock (_lock)
            {
                return _catchUp.Count;
            }
        }
    }

    public void Touch(string databaseKey) => Touch(databaseKey, timeProvider.GetTimestamp());

    public void Touch(string databaseKey, long timestamp)
    {
        lock (_lock)
        {
            if (!_touched.TryGetValue(databaseKey, out var current) || current < timestamp)
            {
                _touched[databaseKey] = timestamp;
            }
        }
    }

    public void RequestCatchUp(string databaseKey)
    {
        lock (_lock)
        {
            _touched[databaseKey] = timeProvider.GetTimestamp();
            _catchUp.Add(databaseKey);
        }
    }

    public void Remove(string databaseKey)
    {
        lock (_lock)
        {
            _touched.Remove(databaseKey);
            _catchUp.Remove(databaseKey);
        }
    }

    public bool Contains(string databaseKey)
    {
        lock (_lock)
        {
            return _touched.ContainsKey(databaseKey);
        }
    }

    public IReadOnlyList<string> Snapshot() => Snapshot(null);

    public IReadOnlyList<string> Snapshot(List<string>? expiredSink)
    {
        var now = timeProvider.GetTimestamp();
        lock (_lock)
        {
            var keys = new List<string>(_touched.Count);
            List<string>? expired = null;
            foreach (var (key, touched) in _touched)
            {
                if (timeProvider.GetElapsedTime(touched, now) > Retention)
                {
                    (expired ??= []).Add(key);
                    continue;
                }

                keys.Add(key);
            }

            if (expired is not null)
            {
                for (var i = 0; i < expired.Count; i++)
                {
                    _touched.Remove(expired[i]);
                }

                expiredSink?.AddRange(expired);
            }

            keys.Sort(StringComparer.Ordinal);
            return keys;
        }
    }

    public IReadOnlyList<string> DrainCatchUp()
    {
        lock (_lock)
        {
            if (_catchUp.Count == 0)
            {
                return [];
            }

            var keys = _catchUp.ToList();
            _catchUp.Clear();
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }
    }
}
