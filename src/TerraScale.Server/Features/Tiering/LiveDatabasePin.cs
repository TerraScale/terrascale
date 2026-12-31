namespace TerraScale.Server.Features.Tiering;

public sealed class LiveDatabasePin
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _references = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _projects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private bool _holdAll;
    private Func<string, bool>? _consistencyChecker;

    internal void SetConsistencyChecker(Func<string, bool> checker) => Volatile.Write(ref _consistencyChecker, checker);

    internal bool HasConsistencyState(string databaseKey) => Volatile.Read(ref _consistencyChecker)?.Invoke(databaseKey) == true;

    public LiveDatabasePin(TieredStorageConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        MaxPinnedDatabasesPerProject = Math.Max(0, config.MaxLivePinnedDatabasesPerProject);
    }

    public int MaxPinnedDatabasesPerProject { get; }

    public bool TryPin(string projectId, string databaseKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        lock (_lock)
        {
            if (_references.TryGetValue(databaseKey, out var count))
            {
                _references[databaseKey] = count + 1;
                return true;
            }

            if (!_projects.TryGetValue(projectId, out var pinned))
            {
                if (MaxPinnedDatabasesPerProject == 0)
                {
                    return false;
                }

                pinned = new HashSet<string>(StringComparer.Ordinal);
                _projects[projectId] = pinned;
            }
            else if (pinned.Count >= MaxPinnedDatabasesPerProject)
            {
                return false;
            }

            pinned.Add(databaseKey);
            _references[databaseKey] = 1;
            return true;
        }
    }

    public void Unpin(string projectId, string databaseKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        lock (_lock)
        {
            if (!_references.TryGetValue(databaseKey, out var count))
            {
                return;
            }

            if (count > 1)
            {
                _references[databaseKey] = count - 1;
                return;
            }

            _references.Remove(databaseKey);
            if (_projects.TryGetValue(projectId, out var pinned) && pinned.Remove(databaseKey) && pinned.Count == 0)
            {
                _projects.Remove(projectId);
            }
        }
    }

    public void HoldAll(bool hold)
    {
        lock (_lock)
        {
            _holdAll = hold;
        }
    }

    public void Hold(string databaseKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        lock (_lock)
        {
            _held.Add(databaseKey);
        }
    }

    public void Release(string databaseKey, Func<string, bool> stillNeeded)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        ArgumentNullException.ThrowIfNull(stillNeeded);
        lock (_lock)
        {
            if (!stillNeeded(databaseKey))
            {
                _held.Remove(databaseKey);
            }
        }
    }

    public bool IsHeld(string databaseKey)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);
        lock (_lock)
        {
            return _holdAll || _held.Contains(databaseKey);
        }
    }

    public bool IsPinned(string databaseKey)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);
        lock (_lock)
        {
            return _holdAll || _held.Contains(databaseKey) || _references.ContainsKey(databaseKey) || HasConsistencyState(databaseKey);
        }
    }

    public IDisposable? PinLease(string projectId, string databaseKey) =>
        TryPin(projectId, databaseKey) ? new Lease(this, projectId, databaseKey) : null;

    private sealed class Lease(LiveDatabasePin owner, string projectId, string databaseKey) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unpin(projectId, databaseKey);
            }
        }
    }
}
