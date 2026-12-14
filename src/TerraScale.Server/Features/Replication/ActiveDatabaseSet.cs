namespace TerraScale.Server.Features.Replication;

public sealed class ActiveDatabaseSet(TimeProvider timeProvider, TimeSpan retention)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _touched = new(StringComparer.Ordinal);
    private readonly HashSet<string> _catchUp = new(StringComparer.Ordinal);
    private IReadOnlyList<string>? _cachedSnapshot;
    private long _oldestTimestamp = long.MaxValue;
    private long _structureVersion;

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
            if (!_touched.TryGetValue(databaseKey, out var current))
            {
                _touched[databaseKey] = timestamp;
                if (timestamp < _oldestTimestamp)
                {
                    _oldestTimestamp = timestamp;
                }

                _cachedSnapshot = null;
                _structureVersion++;
            }
            else if (current < timestamp)
            {
                _touched[databaseKey] = timestamp;
            }
        }
    }

    public void RequestCatchUp(string databaseKey)
    {
        var now = timeProvider.GetTimestamp();
        lock (_lock)
        {
            var added = !_touched.ContainsKey(databaseKey);
            _touched[databaseKey] = now;
            if (added)
            {
                if (now < _oldestTimestamp)
                {
                    _oldestTimestamp = now;
                }

                _cachedSnapshot = null;
                _structureVersion++;
            }

            _catchUp.Add(databaseKey);
        }
    }

    public void Remove(string databaseKey)
    {
        lock (_lock)
        {
            if (_touched.Remove(databaseKey))
            {
                _cachedSnapshot = null;
                _structureVersion++;
                if (_touched.Count == 0)
                {
                    _oldestTimestamp = long.MaxValue;
                }
            }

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
        string[] activeKeys;
        long version;
        lock (_lock)
        {
            if (_touched.Count == 0)
            {
                return [];
            }

            if (_cachedSnapshot is { } cached && timeProvider.GetElapsedTime(_oldestTimestamp, now) <= Retention)
            {
                return cached;
            }

            var keys = new List<string>(_touched.Count);
            List<string>? expired = null;
            var nextOldest = long.MaxValue;
            foreach (var (key, touched) in _touched)
            {
                if (timeProvider.GetElapsedTime(touched, now) > Retention)
                {
                    (expired ??= []).Add(key);
                    continue;
                }

                if (touched < nextOldest)
                {
                    nextOldest = touched;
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
                _structureVersion++;
            }

            _oldestTimestamp = nextOldest;
            if (keys.Count == 0)
            {
                _cachedSnapshot = [];
                return [];
            }

            if (expired is null && _cachedSnapshot is { } stillValid)
            {
                return stillValid;
            }

            activeKeys = keys.ToArray();
            version = _structureVersion;
        }

        Array.Sort(activeKeys, StringComparer.Ordinal);
        var readOnly = Array.AsReadOnly(activeKeys);
        lock (_lock)
        {
            if (_structureVersion == version)
            {
                _cachedSnapshot = readOnly;
            }
        }

        return readOnly;
    }

    public IReadOnlyList<string> DrainCatchUp()
    {
        lock (_lock)
        {
            if (_catchUp.Count == 0)
            {
                return [];
            }

            var keys = _catchUp.ToArray();
            _catchUp.Clear();
            Array.Sort(keys, StringComparer.Ordinal);
            return keys;
        }
    }
}
