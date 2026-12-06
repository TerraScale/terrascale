using Microsoft.Data.Sqlite;

namespace TerraScale.Engine.Storage;

public enum HotState
{
    Unknown,
    Hot,
    Evicting,
    Cold,
}

public sealed record HotDatabaseInfo(string DatabaseKey, long LastAccessTimestamp, long DiskBytes);

public sealed class DbLeaseSlot
{
    private int _activeReaders;
    private long _lastAccessTimestamp;
    private long _diskBytes;
    private long _restoreEpoch;

    internal DbLeaseSlot(string databaseKey, string path)
    {
        DatabaseKey = databaseKey;
        Path = path;
    }

    public string DatabaseKey { get; }

    public string Path { get; }

    public HotState State { get; internal set; }

    public int ActiveReaders => Volatile.Read(ref _activeReaders);

    public long LastAccessTimestamp => Interlocked.Read(ref _lastAccessTimestamp);

    public long DiskBytes => Interlocked.Read(ref _diskBytes);

    public long RestoreEpoch => Interlocked.Read(ref _restoreEpoch);

    internal LinkedListNode<DbLeaseSlot>? Node { get; set; }

    internal void Touch(long timestamp) => Interlocked.Exchange(ref _lastAccessTimestamp, timestamp);

    internal void SetDiskBytes(long bytes) => Interlocked.Exchange(ref _diskBytes, bytes);

    internal void SetRestoreEpoch(long epoch) => Interlocked.Exchange(ref _restoreEpoch, epoch);

    internal void EnterReader() => Interlocked.Increment(ref _activeReaders);

    internal void ExitReader() => Interlocked.Decrement(ref _activeReaders);

    internal SqliteConnection Track(SqliteConnection connection)
    {
        var tracker = new ReaderTracker(this);
        connection.StateChange += tracker.OnStateChange;
        return connection;
    }

    private sealed class ReaderTracker(DbLeaseSlot slot)
    {
        private int _released;

        public void OnStateChange(object? sender, System.Data.StateChangeEventArgs e)
        {
            if (e.CurrentState == System.Data.ConnectionState.Closed && Interlocked.Exchange(ref _released, 1) == 0)
            {
                slot.ExitReader();
                if (sender is SqliteConnection connection)
                {
                    connection.StateChange -= OnStateChange;
                }
            }
        }
    }
}

public sealed class HotDatabaseCache
{
    public const int DefaultCapacity = 4096;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, DbLeaseSlot> _slots = new(StringComparer.Ordinal);
    private readonly LinkedList<DbLeaseSlot> _lru = new();
    private readonly TimeProvider _timeProvider;
    private long _evictions;

    public HotDatabaseCache(int capacity, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _timeProvider = timeProvider;
    }

    public int Capacity { get; }

    public long Evictions => Interlocked.Read(ref _evictions);

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _slots.Count;
            }
        }
    }

    public bool IsHot(string databaseKey)
    {
        lock (_lock)
        {
            return _slots.TryGetValue(databaseKey, out var slot) && slot.State == HotState.Hot;
        }
    }

    public DbLeaseSlot? Peek(string databaseKey)
    {
        lock (_lock)
        {
            return _slots.GetValueOrDefault(databaseKey);
        }
    }

    public DbLeaseSlot? TryEnterReader(string databaseKey)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(databaseKey, out var slot) || slot.State != HotState.Hot)
            {
                return null;
            }

            slot.EnterReader();
            Promote(slot);
            return slot;
        }
    }

    public DbLeaseSlot? TryEnterMaintenanceReader(string databaseKey)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(databaseKey, out var slot) || slot.State != HotState.Hot)
            {
                return null;
            }

            slot.EnterReader();
            return slot;
        }
    }

    public IReadOnlyList<string> SnapshotPaths()
    {
        lock (_lock)
        {
            var paths = new List<string>(_slots.Count);
            foreach (var slot in _slots.Values)
            {
                if (slot.State == HotState.Hot)
                {
                    paths.Add(slot.Path);
                }
            }

            return paths;
        }
    }

    public DbLeaseSlot Admit(string databaseKey, string path, long diskBytes, long restoreEpoch, List<DbLeaseSlot> evicted)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(databaseKey, out var slot))
            {
                slot = new DbLeaseSlot(databaseKey, path);
                slot.Node = _lru.AddFirst(slot);
                _slots[databaseKey] = slot;
            }

            slot.State = HotState.Hot;
            slot.SetDiskBytes(diskBytes);
            slot.SetRestoreEpoch(restoreEpoch);
            slot.EnterReader();
            Promote(slot);
            EvictOverflowLocked(slot, evicted);
            return slot;
        }
    }

    public bool TryBeginEvict(string databaseKey, out DbLeaseSlot? slot)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(databaseKey, out slot))
            {
                return true;
            }

            if (slot.ActiveReaders > 0 || slot.State != HotState.Hot)
            {
                return false;
            }

            slot.State = HotState.Evicting;
            return true;
        }
    }

    public void CancelEvict(DbLeaseSlot slot)
    {
        lock (_lock)
        {
            if (slot.State == HotState.Evicting && _slots.TryGetValue(slot.DatabaseKey, out var current) && ReferenceEquals(current, slot))
            {
                slot.State = HotState.Hot;
            }
        }
    }

    public DbLeaseSlot? Remove(string databaseKey, HotState finalState)
    {
        lock (_lock)
        {
            if (!_slots.Remove(databaseKey, out var slot))
            {
                return null;
            }

            if (slot.Node is { } node)
            {
                _lru.Remove(node);
                slot.Node = null;
            }

            slot.State = finalState;
            return slot;
        }
    }

    public IReadOnlyList<HotDatabaseInfo> Snapshot()
    {
        lock (_lock)
        {
            var list = new List<HotDatabaseInfo>(_slots.Count);
            for (var node = _lru.First; node is not null; node = node.Next)
            {
                var slot = node.Value;
                if (slot.State == HotState.Hot)
                {
                    list.Add(new HotDatabaseInfo(slot.DatabaseKey, slot.LastAccessTimestamp, slot.DiskBytes));
                }
            }

            return list;
        }
    }

    public int TrimIdle(List<DbLeaseSlot> evicted)
    {
        lock (_lock)
        {
            var before = evicted.Count;
            EvictOverflowLocked(null, evicted);
            return evicted.Count - before;
        }
    }

    private void Promote(DbLeaseSlot slot)
    {
        slot.Touch(_timeProvider.GetTimestamp());
        if (slot.Node is { } node && !ReferenceEquals(_lru.First, node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    private void EvictOverflowLocked(DbLeaseSlot? keep, List<DbLeaseSlot> evicted)
    {
        var node = _lru.Last;
        while (_slots.Count > Capacity && node is not null)
        {
            var previous = node.Previous;
            var candidate = node.Value;
            if (!ReferenceEquals(candidate, keep) && candidate.State == HotState.Hot && candidate.ActiveReaders == 0)
            {
                _lru.Remove(node);
                candidate.Node = null;
                _slots.Remove(candidate.DatabaseKey);
                candidate.State = HotState.Unknown;
                evicted.Add(candidate);
                Interlocked.Increment(ref _evictions);
            }

            node = previous;
        }
    }
}
