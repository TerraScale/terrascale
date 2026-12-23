namespace TerraScale.Server.Features.Replication;

public sealed class CascadeSplitReport
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _databases = new(StringComparer.Ordinal);
    private long _children;

    public long Children
    {
        get
        {
            lock (_lock)
            {
                return _children;
            }
        }
    }

    public int Databases
    {
        get
        {
            lock (_lock)
            {
                return _databases.Count;
            }
        }
    }

    public bool Note(string databaseKey, long children)
    {
        lock (_lock)
        {
            var previous = _databases.GetValueOrDefault(databaseKey);
            if (children > 0) { _databases[databaseKey] = children; } else { _databases.Remove(databaseKey); }
            _children += children - previous;
            return children != previous;
        }
    }

    public void Forget(string databaseKey) => Note(databaseKey, 0);
}
