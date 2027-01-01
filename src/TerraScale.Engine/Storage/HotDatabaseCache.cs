using System.Collections.Concurrent;

namespace TerraScale.Engine.Storage;

internal enum DeferredOpsState
{
    Unknown = 0,
    None = 1,
    Present = 2,
}

public enum HotState
{
    Unknown,
    Hot,
    Evicting,
    Cold,
}

public sealed record HotDatabaseInfo(string DatabaseKey, long LastAccessTimestamp, long DiskBytes);

internal sealed class WriteClockCell(string databaseKey)
{
    private long _lastUtcTicks;
    private int _seeded;

    public string DatabaseKey { get; } = databaseKey;

    public bool IsSeeded => Volatile.Read(ref _seeded) != 0;

    public bool TryMarkSeeded() => Interlocked.CompareExchange(ref _seeded, 1, 0) == 0;

    public long NextUtcTicks(long wallUtcTicks)
    {
        while (true)
        {
            var prev = Volatile.Read(ref _lastUtcTicks);
            var next = wallUtcTicks > prev ? wallUtcTicks : prev + 1;
            if (Interlocked.CompareExchange(ref _lastUtcTicks, next, prev) == prev)
            {
                return next;
            }
        }
    }

    public void ObserveUtcTicks(long utcTicks)
    {
        while (true)
        {
            var prev = Volatile.Read(ref _lastUtcTicks);
            if (utcTicks <= prev)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastUtcTicks, utcTicks, prev) == prev)
            {
                return;
            }
        }
    }
}

public sealed partial class HotDatabaseCache
{
    public const int DefaultCapacity = 4096;

    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, DbLeaseSlot> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WriteClockCell> _writeClocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _coldWriteEpochs = new(StringComparer.Ordinal);
    private readonly LinkedList<DbLeaseSlot> _lru = new();
    private readonly TimeProvider _timeProvider;
    private readonly bool _isSystemTime;
    private KeyedGatePool? _gates;
    private DbLeaseSlot? _lruHead;
    private DbLeaseSlot? _lastSlot;
    private WriteClockCell? _lastWriteClock;
    private long _evictions;

    public HotDatabaseCache(int capacity, TimeProvider timeProvider, KeyedGatePool? gates = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _timeProvider = timeProvider;
        _isSystemTime = ReferenceEquals(timeProvider, TimeProvider.System);
        _gates = gates;
    }

    internal void AttachGates(KeyedGatePool gates) => Interlocked.CompareExchange(ref _gates, gates, null);

    public int Capacity { get; }

    public long Evictions => Interlocked.Read(ref _evictions);

    public int Count => _slots.Count;

    internal WriteClockCell GetWriteClock(string databaseKey)
    {
        var cached = Volatile.Read(ref _lastWriteClock);
        if (cached is not null && ReferenceEquals(databaseKey, cached.DatabaseKey))
        {
            return cached;
        }

        var cell = _writeClocks.GetOrAdd(databaseKey, static key => new WriteClockCell(key));
        Volatile.Write(ref _lastWriteClock, cell);
        return cell;
    }

    internal long GetWriteEpoch(string databaseKey)
    {
        if (Peek(databaseKey) is { } slot)
        {
            return slot.WriteEpoch;
        }

        return _coldWriteEpochs.TryGetValue(databaseKey, out var cold) ? cold : 0L;
    }

    internal void BumpWriteEpoch(string databaseKey)
    {
        if (Peek(databaseKey) is { } slot)
        {
            slot.BumpWriteEpoch();
            return;
        }

        _coldWriteEpochs.AddOrUpdate(databaseKey, 1L, static (_, current) => current + 1L);
    }

    private void RecordColdWriteEpoch(DbLeaseSlot slot)
    {
        var epoch = slot.WriteEpoch;
        if (epoch > 0)
        {
            _coldWriteEpochs.AddOrUpdate(slot.DatabaseKey, static (_, next) => next, static (_, current, next) => Math.Max(current, next), epoch);
        }
    }

    internal bool TryGetHotWriteEpoch(string databaseKey, out long epoch)
    {
        if (_slots.TryGetValue(databaseKey, out var slot) && slot.State == HotState.Hot)
        {
            epoch = slot.WriteEpoch;
            return true;
        }

        epoch = 0;
        return false;
    }

    public bool IsHot(string databaseKey) =>
        databaseKey is not null && _slots.TryGetValue(databaseKey, out var slot) && slot.State == HotState.Hot;

    public DbLeaseSlot? Peek(string databaseKey)
    {
        if (databaseKey is null)
        {
            return null;
        }

        var last = Volatile.Read(ref _lastSlot);
        if (last is not null && ReferenceEquals(databaseKey, last.DatabaseKey) && last.State == HotState.Hot)
        {
            return last;
        }

        return _slots.GetValueOrDefault(databaseKey);
    }

    public DbLeaseSlot? TryEnterReader(string databaseKey)
    {
        if (databaseKey is null)
        {
            return null;
        }

        var last = Volatile.Read(ref _lastSlot);
        DbLeaseSlot? slot;
        if (last is not null && ReferenceEquals(databaseKey, last.DatabaseKey) && last.TryEnterHotReader())
        {
            slot = last;
        }
        else if (_slots.TryGetValue(databaseKey, out slot) && slot.TryEnterHotReader())
        {
            if (!ReferenceEquals(last, slot))
            {
                Volatile.Write(ref _lastSlot, slot);
            }
        }
        else
        {
            return null;
        }

        var shouldPromote = _isSystemTime ? slot.TouchIfStale(_timeProvider) : TouchNonSystem(slot);
        if (shouldPromote && !ReferenceEquals(Volatile.Read(ref _lruHead), slot))
        {
            lock (_lock)
            {
                PromoteLocked(slot);
            }
        }

        return slot;
    }

    private bool TouchNonSystem(DbLeaseSlot slot)
    {
        slot.Touch(_timeProvider.GetTimestamp());
        return true;
    }

    public DbLeaseSlot? TryEnterMaintenanceReader(string databaseKey)
    {
        if (databaseKey is null || !_slots.TryGetValue(databaseKey, out var slot) || !slot.TryEnterHotReader())
        {
            return null;
        }

        return slot;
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
        DbLeaseSlot slot;
        int evictedStart;
        lock (_lock)
        {
            evictedStart = evicted.Count;
            if (!_slots.TryGetValue(databaseKey, out slot!))
            {
                slot = new DbLeaseSlot(databaseKey, path, LeftTransactions);
                if (_coldWriteEpochs.TryGetValue(databaseKey, out var priorEpoch) && priorEpoch > 0)
                {
                    slot.SeedWriteEpoch(priorEpoch);
                }
                slot.Node = _lru.AddFirst(slot);
                _slots[databaseKey] = slot;
                Volatile.Write(ref _lruHead, slot);
            }
            else if (slot.State != HotState.Hot)
            {
                slot.ResetTransientState();
            }

            slot.SetDiskBytes(diskBytes);
            slot.SetRestoreEpoch(restoreEpoch);
            slot.State = HotState.Hot;
            slot.EnterForAdmit();
            slot.Touch(_timeProvider.GetTimestamp());
            PromoteLocked(slot);
            Volatile.Write(ref _lastSlot, slot);
            EvictOverflowLocked(slot, evicted);
        }

        if (Volatile.Read(ref _gates) is { } gates)
        {
            PinSlotGate(gates, slot);
            UnpinEvicted(gates, evicted, evictedStart);
        }

        return slot;
    }

    public bool TryBeginEvict(string databaseKey, out DbLeaseSlot? slot, bool discard = false)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(databaseKey, out slot))
            {
                return true;
            }

            if (slot.State != HotState.Hot || !slot.TryTransitionToEvicting())
            {
                return false;
            }

            slot.State = HotState.Evicting;
            slot.Discarding = discard;
            ClearLastSlot(slot);
            slot.DrainLivePool();
            slot.CancelPendingGroupWrites();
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
                slot.Discarding = false;
                slot.CancelEvicting();
            }
        }
    }

    public DbLeaseSlot? Remove(string databaseKey, HotState finalState)
    {
        DbLeaseSlot? slot;
        lock (_lock)
        {
            if (!_slots.TryRemove(databaseKey, out slot))
            {
                return null;
            }

            if (slot.Node is { } node)
            {
                _lru.Remove(node);
                slot.Node = null;
                Volatile.Write(ref _lruHead, _lru.First?.Value);
            }

            slot.MarkNotHot();
            slot.State = finalState;
            RecordColdWriteEpoch(slot);
            ClearLastSlot(slot);
            slot.ResetTransientState();
        }

        if (Volatile.Read(ref _gates) is { } gates)
        {
            slot.RequestUnpinWhenDrained(gates);
        }

        return slot;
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
        int before;
        lock (_lock)
        {
            before = evicted.Count;
            EvictOverflowLocked(null, evicted);
        }

        if (Volatile.Read(ref _gates) is { } gates)
        {
            UnpinEvicted(gates, evicted, before);
        }

        return evicted.Count - before;
    }

    private void ClearLastSlot(DbLeaseSlot slot)
    {
        if (ReferenceEquals(Volatile.Read(ref _lastSlot), slot))
        {
            Interlocked.CompareExchange(ref _lastSlot, null, slot);
        }
    }

    private static void PinSlotGate(KeyedGatePool gates, DbLeaseSlot slot)
    {
        if (slot.PinnedGate is not null)
        {
            return;
        }

        var gate = gates.PinEntry(slot.DatabaseKey);
        if (!slot.TrySetPinnedGate(gate))
        {
            gates.UnpinEntry(slot.DatabaseKey, gate);
            return;
        }

        if (slot.State != HotState.Hot)
        {
            slot.RequestUnpinWhenDrained(gates);
        }
    }

    private static void UnpinEvicted(KeyedGatePool gates, List<DbLeaseSlot> evicted, int startIndex)
    {
        for (var i = startIndex; i < evicted.Count; i++)
        {
            evicted[i].RequestUnpinWhenDrained(gates);
        }
    }

    private void PromoteLocked(DbLeaseSlot slot)
    {
        if (slot.Node is { } node && !ReferenceEquals(_lru.First, node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            Volatile.Write(ref _lruHead, slot);
        }
    }

    private void EvictOverflowLocked(DbLeaseSlot? keep, List<DbLeaseSlot> evicted)
    {
        var node = _lru.Last;
        while (_slots.Count > Capacity && node is not null)
        {
            var previous = node.Previous;
            var candidate = node.Value;
            if (!ReferenceEquals(candidate, keep) && candidate.State == HotState.Hot && candidate.TryTransitionToEvicting())
            {
                _lru.Remove(node);
                candidate.Node = null;
                _slots.TryRemove(candidate.DatabaseKey, out _);
                candidate.State = HotState.Unknown;
                RecordColdWriteEpoch(candidate);
                ClearLastSlot(candidate);
                candidate.ResetTransientState();
                evicted.Add(candidate);
                Interlocked.Increment(ref _evictions);
            }

            node = previous;
        }

        Volatile.Write(ref _lruHead, _lru.First?.Value);
    }
}
