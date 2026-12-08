namespace TerraScale.Server.Features.Replication;

public sealed record OpLogDatabaseStatus(
    string DatabaseKey,
    long Rows,
    long LastSeq,
    long Horizon,
    string HeldBy,
    long HeldAt,
    DateTimeOffset? HeldSince,
    DateTimeOffset LastPassAt,
    DateTimeOffset? LastCompactedAt,
    long RemovedLast,
    long RemovedTotal);

public sealed record OpLogCompactionSummary(
    bool Enabled,
    long RetentionSeconds,
    long PeerHoldBoundSeconds,
    int TrackedDatabases,
    int PendingDatabases,
    DateTimeOffset? LastPassAt,
    long RemovedTotal,
    IReadOnlyList<OpLogDatabaseStatus> Databases);

public sealed class OpLogCompactionReport(OpLogCompactionConfig config)
{
    private const int ListedDatabases = 10;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, OpLogDatabaseStatus> _databases = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastPassAt;
    private long _removedTotal;
    private int _pending;

    public OpLogDatabaseStatus? Get(string databaseKey)
    {
        lock (_lock)
        {
            return _databases.GetValueOrDefault(databaseKey);
        }
    }

    public void Record(OpLogDatabaseStatus status)
    {
        lock (_lock)
        {
            _databases[status.DatabaseKey] = status;
            _removedTotal += status.RemovedLast;
            _lastPassAt = status.LastPassAt;
        }
    }

    public void Forget(string databaseKey)
    {
        lock (_lock)
        {
            _databases.Remove(databaseKey);
        }
    }

    public void NotePending(int pending)
    {
        lock (_lock)
        {
            _pending = pending;
        }
    }

    public OpLogCompactionSummary Snapshot()
    {
        lock (_lock)
        {
            var listed = _databases.Values
                .OrderByDescending(static d => string.Equals(d.DatabaseKey, Infrastructure.SystemStore.SystemDb, StringComparison.Ordinal))
                .ThenByDescending(static d => d.Rows)
                .Take(ListedDatabases)
                .ToList();
            return new OpLogCompactionSummary(
                config.Enabled,
                (long)config.Retention.TotalSeconds,
                (long)config.PeerHoldBound.TotalSeconds,
                _databases.Count,
                _pending,
                _lastPassAt,
                _removedTotal,
                listed);
        }
    }
}
