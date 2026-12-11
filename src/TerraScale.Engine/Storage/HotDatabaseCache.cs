using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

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

public sealed class DbLeaseSlot
{
    private const int NotHotBit = 1 << 30;
    private const int ReaderCountMask = NotHotBit - 1;
    private const int MaxCachedConnections = 8;
    private const int MaxLiveConnections = 16;

    private int _leaseState = NotHotBit;
    private int _state = (int)HotState.Unknown;
    private long _lastAccessTimestamp;
    private long _diskBytes;
    private long _restoreEpoch;
    private CompiledSchemaCatalog? _catalog;
    private int _schemaVersion;
    private int _displacedUniquesState;
    private int _deferredOpsState;
    private LiveConnectionEntry? _fastLive;
    private readonly LiveConnectionEntry?[] _overflowPool = new LiveConnectionEntry?[MaxLiveConnections];
    private int _overflowCount;
    private readonly Lock _poolLock = new();
    private readonly RawHotEntry?[] _rawPool = new RawHotEntry?[MaxLiveConnections];
    private CollectionHistoryCache? _collectionHistories;
    private readonly ConcurrentDictionary<string, (long MaxSeq, long MaxHlc)> _originWatermarks = new(StringComparer.Ordinal);
    private readonly Lock _tombstoneLock = new();
    private ConcurrentDictionary<string, DatabaseTombstone>? _tombstones;
    private long _tombstoneVersion;
    private readonly ConcurrentBag<SqliteConnection> _openConnections = [];
    private int _openConnectionCount;
    private int _cacheSizeKb = SqliteAdapter.CacheSizeKb;
    private int _groupLeaderActive;

    internal readonly ConcurrentQueue<PendingGroupWrite> GroupWrites = new();

    internal DbLeaseSlot(string databaseKey, string path)
    {
        DatabaseKey = databaseKey;
        Path = path;
        ConnectionString = SqliteAdapter.BuildPooledConnectionString(path);
    }

    public string DatabaseKey { get; }

    public string Path { get; }

    internal string ConnectionString { get; }

    public HotState State
    {
        get => (HotState)Volatile.Read(ref _state);
        internal set => Volatile.Write(ref _state, (int)value);
    }

    public int ActiveReaders => Volatile.Read(ref _leaseState) & ReaderCountMask;

    public long LastAccessTimestamp => Interlocked.Read(ref _lastAccessTimestamp);

    public long DiskBytes => Interlocked.Read(ref _diskBytes);

    public long RestoreEpoch => Interlocked.Read(ref _restoreEpoch);

    internal LinkedListNode<DbLeaseSlot>? Node { get; set; }

    internal CompiledSchemaCatalog? Catalog => Volatile.Read(ref _catalog);

    internal int SchemaVersion => Volatile.Read(ref _schemaVersion);

    internal int DisplacedUniquesState => Volatile.Read(ref _displacedUniquesState);

    internal DeferredOpsState DeferredOpsState => (DeferredOpsState)Volatile.Read(ref _deferredOpsState);

    internal ConcurrentDictionary<string, DatabaseTombstone>? Tombstones => Volatile.Read(ref _tombstones);

    internal long TombstoneVersion => Interlocked.Read(ref _tombstoneVersion);

    internal CollectionHistoryCache? CollectionHistories
    {
        get => Volatile.Read(ref _collectionHistories);
        set => Volatile.Write(ref _collectionHistories, value);
    }

    internal CollectionHistoryCache GetOrCreateCollectionHistories()
    {
        var existing = Volatile.Read(ref _collectionHistories);
        if (existing is not null)
        {
            return existing;
        }

        var created = new CollectionHistoryCache();
        return Interlocked.CompareExchange(ref _collectionHistories, created, null) ?? created;
    }

    internal void SetCatalog(CompiledSchemaCatalog catalog) => Volatile.Write(ref _catalog, catalog);

    internal void InvalidateCatalog()
    {
        Volatile.Write(ref _catalog, null);
        Interlocked.Increment(ref _schemaVersion);
        CancelPendingGroupWrites();
    }

    internal bool IsGroupLeaderActive => Volatile.Read(ref _groupLeaderActive) != 0;

    internal void EnterGroupLeader() => Interlocked.Exchange(ref _groupLeaderActive, 1);

    internal void ExitGroupLeader() => Interlocked.Exchange(ref _groupLeaderActive, 0);

    internal void CancelPendingGroupWrites()
    {
        while (GroupWrites.TryDequeue(out var pending))
        {
            pending.CancelToSlowPath();
        }
    }

    internal void SetDisplacedUniquesState(int state) => Volatile.Write(ref _displacedUniquesState, state);

    internal void MarkDisplacedUniquesPresent() => Volatile.Write(ref _displacedUniquesState, 2);

    internal void SetDeferredOpsState(DeferredOpsState state) => Volatile.Write(ref _deferredOpsState, (int)state);

    internal bool TryGetOriginWatermark(string originNode, out (long MaxSeq, long MaxHlc) watermark) =>
        _originWatermarks.TryGetValue(originNode, out watermark);

    internal void UpdateOriginWatermark(string originNode, long maxSeq, long maxHlc) =>
        _originWatermarks.AddOrUpdate(
            originNode,
            static (_, next) => next,
            static (_, current, next) => (Math.Max(current.MaxSeq, next.MaxSeq), Math.Max(current.MaxHlc, next.MaxHlc)),
            (MaxSeq: maxSeq, MaxHlc: maxHlc));

    internal void ClearOriginWatermarks() => _originWatermarks.Clear();

    internal void TryInstallTombstones(long expectedVersion, ConcurrentDictionary<string, DatabaseTombstone> map)
    {
        lock (_tombstoneLock)
        {
            if (_tombstoneVersion == expectedVersion && _tombstones is null)
            {
                Volatile.Write(ref _tombstones, map);
            }
        }
    }

    internal void UpsertTombstone(string databaseKey, long hlc, string originNode)
    {
        lock (_tombstoneLock)
        {
            _tombstoneVersion++;
            if (_tombstones is { } map)
            {
                if (!map.TryGetValue(databaseKey, out var existing)
                    || hlc > existing.Hlc
                    || (hlc == existing.Hlc && StringComparer.Ordinal.Compare(originNode, existing.OriginNode) > 0))
                {
                    map[databaseKey] = new DatabaseTombstone(databaseKey, hlc, originNode);
                }
            }
        }
    }

    internal void ClearTombstones()
    {
        lock (_tombstoneLock)
        {
            _tombstoneVersion++;
            Volatile.Write(ref _tombstones, null);
        }
    }

    internal void ResetTransientState()
    {
        DrainLivePool();
        InvalidateCatalog();
        SetDisplacedUniquesState(0);
        SetDeferredOpsState(DeferredOpsState.Unknown);
        ClearOriginWatermarks();
        ClearTombstones();
        Volatile.Write(ref _collectionHistories, null);
        CancelPendingGroupWrites();
    }

    internal bool TryPopLive([NotNullWhen(true)] out LiveConnectionEntry? entry)
    {
        var fast = Interlocked.Exchange(ref _fastLive, null);
        if (fast is not null)
        {
            if (IsLiveEntryReusable(fast))
            {
                entry = fast;
                return true;
            }

            fast.Connection.Dispose();
        }

        while (Volatile.Read(ref _overflowCount) > 0)
        {
            LiveConnectionEntry? candidate;
            lock (_poolLock)
            {
                if (_overflowCount == 0)
                {
                    break;
                }

                var idx = --_overflowCount;
                candidate = _overflowPool[idx];
                _overflowPool[idx] = null;
            }

            if (candidate is not null)
            {
                if (IsLiveEntryReusable(candidate))
                {
                    entry = candidate;
                    return true;
                }

                candidate.Connection.Dispose();
            }
        }

        entry = null;
        return false;
    }

    internal void ReturnLive(LiveConnectionEntry entry)
    {
        var pooled = false;
        if (IsLiveEntryReusable(entry)
            && State == HotState.Hot
            && (Volatile.Read(ref _leaseState) & NotHotBit) == 0)
        {
            if (Interlocked.CompareExchange(ref _fastLive, entry, null) is null)
            {
                pooled = true;
            }
            else
            {
                lock (_poolLock)
                {
                    if (_overflowCount < _overflowPool.Length
                        && State == HotState.Hot
                        && (Volatile.Read(ref _leaseState) & NotHotBit) == 0)
                    {
                        _overflowPool[_overflowCount++] = entry;
                        pooled = true;
                    }
                }
            }

            if (pooled && (State != HotState.Hot || (Volatile.Read(ref _leaseState) & NotHotBit) != 0))
            {
                DrainLivePool();
            }
        }

        if (!pooled)
        {
            entry.Connection.Dispose();
        }

        ExitReader();
    }

    internal void DrainLivePool()
    {
        var fast = Interlocked.Exchange(ref _fastLive, null);
        fast?.Connection.Dispose();

        while (true)
        {
            LiveConnectionEntry? entry;
            lock (_poolLock)
            {
                if (_overflowCount == 0)
                {
                    break;
                }

                var idx = --_overflowCount;
                entry = _overflowPool[idx];
                _overflowPool[idx] = null;
            }

            entry?.Connection.Dispose();
        }

        for (var i = 0; i < _rawPool.Length; i++)
        {
            Interlocked.Exchange(ref _rawPool[i], null)?.Dispose();
        }
    }

    internal bool TryPopRawLive([NotNullWhen(true)] out RawHotEntry? entry)
    {
        for (var i = 0; i < _rawPool.Length; i++)
        {
            if (Volatile.Read(ref _rawPool[i]) is not null && Interlocked.Exchange(ref _rawPool[i], null) is { } candidate)
            {
                if (IsRawEntryReusable(candidate))
                {
                    SyncRawSchemaVersion(candidate);
                    entry = candidate;
                    return true;
                }

                candidate.Dispose();
            }
        }

        entry = null;
        return false;
    }

    internal void ReturnRawLive(RawHotEntry entry)
    {
        var pooled = false;
        if (IsRawEntryReusable(entry)
            && State == HotState.Hot
            && (Volatile.Read(ref _leaseState) & NotHotBit) == 0)
        {
            for (var i = 0; i < _rawPool.Length; i++)
            {
                if (Volatile.Read(ref _rawPool[i]) is null && Interlocked.CompareExchange(ref _rawPool[i], entry, null) is null)
                {
                    pooled = true;
                    break;
                }
            }

            if (pooled && (State != HotState.Hot || (Volatile.Read(ref _leaseState) & NotHotBit) != 0))
            {
                DrainLivePool();
            }
        }

        if (!pooled)
        {
            entry.Dispose();
        }

        ExitReader();
    }

    private void SyncRawSchemaVersion(RawHotEntry entry)
    {
        var ver = Volatile.Read(ref _schemaVersion);
        if (entry.SchemaVersion != ver)
        {
            entry.State.DisposeCollectionStatements();
            entry.SchemaVersion = ver;
        }
    }

    private static bool IsRawEntryReusable(RawHotEntry entry) =>
        !entry.Handle.IsInvalid
        && !entry.Handle.IsClosed
        && entry.State.CacheSizeKb == SqliteAdapter.CacheSizeKb;

    private static bool IsLiveEntryReusable(LiveConnectionEntry entry) =>
        entry.Connection.State == System.Data.ConnectionState.Open
        && entry.State.CacheSizeKb == SqliteAdapter.CacheSizeKb;

    internal void Touch(long timestamp) => Interlocked.Exchange(ref _lastAccessTimestamp, timestamp);

    internal void TouchSampled(long now, long intervalTicks)
    {
        var prev = Volatile.Read(ref _lastAccessTimestamp);
        if (now - prev >= intervalTicks)
        {
            Volatile.Write(ref _lastAccessTimestamp, now);
        }
    }

    internal void SetDiskBytes(long bytes) => Interlocked.Exchange(ref _diskBytes, bytes);

    internal void SetRestoreEpoch(long epoch) => Interlocked.Exchange(ref _restoreEpoch, epoch);

    internal bool TryEnterHotReader()
    {
        while (true)
        {
            var current = Volatile.Read(ref _leaseState);
            if ((current & NotHotBit) != 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _leaseState, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    internal void EnterForAdmit()
    {
        while (true)
        {
            var current = Volatile.Read(ref _leaseState);
            var next = (current & ReaderCountMask) + 1;
            if (Interlocked.CompareExchange(ref _leaseState, next, current) == current)
            {
                return;
            }
        }
    }

    internal bool TryTransitionToEvicting() =>
        Interlocked.CompareExchange(ref _leaseState, NotHotBit, 0) == 0;

    internal void CancelEvicting() =>
        Interlocked.CompareExchange(ref _leaseState, 0, NotHotBit);

    internal void MarkNotHot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _leaseState);
            var next = current | NotHotBit;
            if (next == current || Interlocked.CompareExchange(ref _leaseState, next, current) == current)
            {
                return;
            }
        }
    }

    internal void ExitReader() => Interlocked.Decrement(ref _leaseState);

    internal bool TryRentOpenConnection([NotNullWhen(true)] out SqliteConnection? connection)
    {
        var currentCacheKb = SqliteAdapter.CacheSizeKb;
        if (Volatile.Read(ref _cacheSizeKb) != currentCacheKb)
        {
            DrainOpenConnections();
            Volatile.Write(ref _cacheSizeKb, currentCacheKb);
            connection = null;
            return false;
        }

        while (_openConnections.TryTake(out var candidate))
        {
            Interlocked.Decrement(ref _openConnectionCount);
            if (candidate.State == ConnectionState.Open
                && candidate.Handle is { IsClosed: false, IsInvalid: false } handle
                && raw.sqlite3_get_autocommit(handle) != 0)
            {
                connection = candidate;
                return true;
            }

            candidate.Dispose();
        }

        connection = null;
        return false;
    }

    internal void ReturnOpenConnection(SqliteConnection connection)
    {
        if (State == HotState.Hot
            && (Volatile.Read(ref _leaseState) & NotHotBit) == 0
            && Volatile.Read(ref _cacheSizeKb) == SqliteAdapter.CacheSizeKb
            && connection.State == ConnectionState.Open
            && connection.Handle is { IsClosed: false, IsInvalid: false } handle
            && raw.sqlite3_get_autocommit(handle) != 0)
        {
            if (Interlocked.Increment(ref _openConnectionCount) <= MaxCachedConnections)
            {
                _openConnections.Add(connection);
                if (State != HotState.Hot || (Volatile.Read(ref _leaseState) & NotHotBit) != 0)
                {
                    DrainOpenConnections();
                }
                return;
            }

            Interlocked.Decrement(ref _openConnectionCount);
        }

        connection.Dispose();
    }

    internal void DrainOpenConnections()
    {
        while (_openConnections.TryTake(out var connection))
        {
            Interlocked.Decrement(ref _openConnectionCount);
            connection.Dispose();
        }

        DrainLivePool();
    }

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

    private static readonly long TouchIntervalTicks = Stopwatch.Frequency / 10;

    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, DbLeaseSlot> _slots = new(StringComparer.Ordinal);
    private readonly LinkedList<DbLeaseSlot> _lru = new();
    private readonly TimeProvider _timeProvider;
    private readonly bool _isSystemTime;
    private DbLeaseSlot? _lruHead;
    private long _evictions;

    public HotDatabaseCache(int capacity, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _timeProvider = timeProvider;
        _isSystemTime = ReferenceEquals(timeProvider, TimeProvider.System);
    }

    public int Capacity { get; }

    public long Evictions => Interlocked.Read(ref _evictions);

    public int Count => _slots.Count;

    public bool IsHot(string databaseKey) =>
        _slots.TryGetValue(databaseKey, out var slot) && slot.State == HotState.Hot;

    public DbLeaseSlot? Peek(string databaseKey) =>
        _slots.GetValueOrDefault(databaseKey);

    public DbLeaseSlot? TryEnterReader(string databaseKey)
    {
        if (!_slots.TryGetValue(databaseKey, out var slot) || !slot.TryEnterHotReader())
        {
            return null;
        }

        if (_isSystemTime)
        {
            slot.TouchSampled(Stopwatch.GetTimestamp(), TouchIntervalTicks);
        }
        else
        {
            slot.Touch(_timeProvider.GetTimestamp());
        }
        if (!ReferenceEquals(Volatile.Read(ref _lruHead), slot))
        {
            lock (_lock)
            {
                PromoteLocked(slot);
            }
        }

        return slot;
    }

    public DbLeaseSlot? TryEnterMaintenanceReader(string databaseKey)
    {
        if (!_slots.TryGetValue(databaseKey, out var slot) || !slot.TryEnterHotReader())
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
        lock (_lock)
        {
            if (!_slots.TryGetValue(databaseKey, out var slot))
            {
                slot = new DbLeaseSlot(databaseKey, path);
                slot.Node = _lru.AddFirst(slot);
                _slots[databaseKey] = slot;
                Volatile.Write(ref _lruHead, slot);
            }
            else if (slot.State != HotState.Hot)
            {
                slot.DrainOpenConnections();
                slot.ResetTransientState();
            }

            slot.SetDiskBytes(diskBytes);
            slot.SetRestoreEpoch(restoreEpoch);
            slot.State = HotState.Hot;
            slot.EnterForAdmit();
            slot.Touch(_timeProvider.GetTimestamp());
            PromoteLocked(slot);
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

            if (slot.State != HotState.Hot || !slot.TryTransitionToEvicting())
            {
                return false;
            }

            slot.State = HotState.Evicting;
            slot.DrainOpenConnections();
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
                slot.CancelEvicting();
            }
        }
    }

    public DbLeaseSlot? Remove(string databaseKey, HotState finalState)
    {
        lock (_lock)
        {
            if (!_slots.TryRemove(databaseKey, out var slot))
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
            slot.DrainOpenConnections();
            slot.ResetTransientState();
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
                candidate.DrainOpenConnections();
                candidate.ResetTransientState();
                evicted.Add(candidate);
                Interlocked.Increment(ref _evictions);
            }

            node = previous;
        }

        Volatile.Write(ref _lruHead, _lru.First?.Value);
    }
}
