using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal sealed record CleanHydratedBaseline(uint ChangeCounter, uint SchemaCookie, long FileLength);

internal sealed class LiveConnectionEntry(SqliteConnection connection, sqlite3 handle, RawHandleState state)
{
    public SqliteConnection Connection { get; } = connection;

    public sqlite3 Handle { get; } = handle;

    public RawHandleState State { get; } = state;
}

internal sealed class RawHotEntry : IDisposable
{
    private int _disposed;
    private bool _dbAdded;

    public RawHotEntry(sqlite3 handle, RawHandleState state, int schemaVersion)
    {
        Handle = handle;
        State = state;
        SchemaVersion = schemaVersion;
        if (NativeSqlite.IsAvailable)
        {
            handle.DangerousAddRef(ref _dbAdded);
            DbPtr = handle.DangerousGetHandle();
            state.DbPtr = DbPtr;
        }
        state.AttachWatchdogHandle(handle);
    }

    public sqlite3 Handle { get; }

    public RawHandleState State { get; }

    public nint DbPtr { get; }

    internal int SchemaVersion;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        State.DisposeAllStatements();
        State.DbPtr = 0;
        if (_dbAdded)
        {
            _dbAdded = false;
            Handle.DangerousRelease();
        }

        Handle.Dispose();
    }
}

public sealed class DbLeaseSlot
{
    private const int NotHotBit = 1 << 30;
    private const int ReaderCountMask = NotHotBit - 1;
    private const int MaxRawPool = 32;
    private const int RawPoolMask = MaxRawPool - 1;
    private const int RawSlotWaitTimeoutMs = 50;
    private const int MaxLiveOverflow = 3;

    [ThreadStatic]
    private static int _rawPoolStartPlusOne;

    private int _leaseState = NotHotBit;
    private int _state = (int)HotState.Unknown;
    private int _lastTouchTick;
    private long _lastAccessTimestamp;
    private long _diskBytes;
    private long _restoreEpoch;
    private CompiledSchemaCatalog? _catalog;
    private int _schemaVersion;
    private int _displacedUniquesState;
    private int _deferredOpsState;
    private LiveConnectionEntry? _fastLive;
    private readonly LiveConnectionEntry?[] _overflowPool = new LiveConnectionEntry?[MaxLiveOverflow];
    private int _overflowCount;
    private readonly Lock _poolLock = new();
    private readonly RawHotEntry?[] _rawPool = new RawHotEntry?[MaxRawPool];
    private readonly object _rawWaitGate = new();
    private int _rawActive;
    private int _rawWaiters;
    private RawHotEntry? _rawWriter;
    private KeyedGatePool.GateEntry? _pinnedGate;
    private CollectionHistoryCache? _collectionHistories;
    private string? _localOriginNode;
    private long _localMaxSeq;
    private long _localMaxHlc;
    private ConcurrentDictionary<string, (long MaxSeq, long MaxHlc)>? _originWatermarks;
    private readonly Lock _tombstoneLock = new();
    private ConcurrentDictionary<string, DatabaseTombstone>? _tombstones;
    private long _tombstoneVersion;
    private int _groupLeaderActive;
    private CleanHydratedBaseline? _cleanHydrated;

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

    internal KeyedGatePool.GateEntry? PinnedGate => Volatile.Read(ref _pinnedGate);

    internal void SetPinnedGate(KeyedGatePool.GateEntry gate) => Volatile.Write(ref _pinnedGate, gate);

    internal bool TrySetPinnedGate(KeyedGatePool.GateEntry gate) =>
        Interlocked.CompareExchange(ref _pinnedGate, gate, null) is null;

    internal KeyedGatePool.GateEntry? TakePinnedGate() => Interlocked.Exchange(ref _pinnedGate, null);

    internal CompiledSchemaCatalog? Catalog => Volatile.Read(ref _catalog);

    internal int SchemaVersion => Volatile.Read(ref _schemaVersion);

    internal int DisplacedUniquesState => Volatile.Read(ref _displacedUniquesState);

    internal DeferredOpsState DeferredOpsState => (DeferredOpsState)Volatile.Read(ref _deferredOpsState);

    internal ConcurrentDictionary<string, DatabaseTombstone>? Tombstones => Volatile.Read(ref _tombstones);

    internal long TombstoneVersion => Interlocked.Read(ref _tombstoneVersion);

    internal CleanHydratedBaseline? CleanHydrated => Volatile.Read(ref _cleanHydrated);

    internal void SetCleanHydrated(CleanHydratedBaseline? baseline) => Volatile.Write(ref _cleanHydrated, baseline);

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

    internal bool TryGetOriginWatermark(string originNode, out (long MaxSeq, long MaxHlc) watermark)
    {
        var local = Volatile.Read(ref _localOriginNode);
        if (local is not null && (ReferenceEquals(local, originNode) || string.Equals(local, originNode, StringComparison.Ordinal)))
        {
            var seq = Volatile.Read(ref _localMaxSeq);
            var hlc = Volatile.Read(ref _localMaxHlc);
            if (seq > 0 || hlc > 0)
            {
                watermark = (seq, hlc);
                return true;
            }

            watermark = default;
            return false;
        }

        if (Volatile.Read(ref _originWatermarks) is { } map)
        {
            return map.TryGetValue(originNode, out watermark);
        }

        watermark = default;
        return false;
    }

    internal void UpdateOriginWatermark(string originNode, long maxSeq, long maxHlc)
    {
        var local = Volatile.Read(ref _localOriginNode);
        if (local is null)
        {
            local = Interlocked.CompareExchange(ref _localOriginNode, originNode, null) ?? originNode;
        }

        if (ReferenceEquals(local, originNode) || string.Equals(local, originNode, StringComparison.Ordinal))
        {
            UpdateMax(ref _localMaxSeq, maxSeq);
            UpdateMax(ref _localMaxHlc, maxHlc);
            return;
        }

        var map = Volatile.Read(ref _originWatermarks);
        if (map is null)
        {
            var created = new ConcurrentDictionary<string, (long MaxSeq, long MaxHlc)>(StringComparer.Ordinal);
            map = Interlocked.CompareExchange(ref _originWatermarks, created, null) ?? created;
        }

        map.AddOrUpdate(
            originNode,
            static (_, next) => next,
            static (_, current, next) => (Math.Max(current.MaxSeq, next.MaxSeq), Math.Max(current.MaxHlc, next.MaxHlc)),
            (MaxSeq: maxSeq, MaxHlc: maxHlc));
    }

    internal Dictionary<string, (long MaxSeq, long MaxHlc)> SnapshotOriginWatermarks()
    {
        var map = Volatile.Read(ref _originWatermarks);
        var result = new Dictionary<string, (long MaxSeq, long MaxHlc)>((map?.Count ?? 0) + 1, StringComparer.Ordinal);
        var local = Volatile.Read(ref _localOriginNode);
        if (local is not null)
        {
            var seq = Volatile.Read(ref _localMaxSeq);
            var hlc = Volatile.Read(ref _localMaxHlc);
            if (seq > 0 || hlc > 0)
            {
                result[local] = (seq, hlc);
            }
        }

        if (map is not null)
        {
            foreach (var pair in map)
            {
                result[pair.Key] = pair.Value;
            }
        }

        return result;
    }

    internal void ClearOriginWatermarks()
    {
        Volatile.Write(ref _localMaxSeq, 0);
        Volatile.Write(ref _localMaxHlc, 0);
        Volatile.Write(ref _localOriginNode, null);
        Volatile.Read(ref _originWatermarks)?.Clear();
    }

    private static void UpdateMax(ref long target, long candidate)
    {
        var current = Volatile.Read(ref target);
        while (candidate > current)
        {
            var prev = Interlocked.CompareExchange(ref target, candidate, current);
            if (prev == current)
            {
                return;
            }

            current = prev;
        }
    }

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
        Volatile.Write(ref _cleanHydrated, null);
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

        Interlocked.Exchange(ref _rawWriter, null)?.Dispose();
    }

    internal RawHotEntry? TakeDedicatedWriter()
    {
        var entry = Interlocked.Exchange(ref _rawWriter, null);
        if (entry is null)
        {
            return null;
        }

        if (IsRawEntryReusable(entry))
        {
            SyncRawSchemaVersion(entry);
            return entry;
        }

        entry.Dispose();
        return null;
    }

    internal void ReturnDedicatedWriter(RawHotEntry entry)
    {
        var pooled = false;
        if (IsRawEntryReusableForReturn(entry)
            && State == HotState.Hot
            && (Volatile.Read(ref _leaseState) & NotHotBit) == 0)
        {
            if (Interlocked.CompareExchange(ref _rawWriter, entry, null) is null)
            {
                pooled = true;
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
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetRawPoolStart()
    {
        var s = _rawPoolStartPlusOne;
        if (s == 0)
        {
            s = (Environment.CurrentManagedThreadId & RawPoolMask) + 1;
            _rawPoolStartPlusOne = s;
        }

        return s - 1;
    }

    internal bool TryAcquireRawSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _rawActive);
            if (current >= MaxRawPool) { break; }
            if (Interlocked.CompareExchange(ref _rawActive, current + 1, current) == current) { return true; }
        }
        return TryAcquireRawSlotContended();
    }

    private bool TryAcquireRawSlotContended()
    {
        var deadline = Environment.TickCount64 + RawSlotWaitTimeoutMs;
        Interlocked.Increment(ref _rawWaiters);
        try
        {
            while (true)
            {
                var current = Volatile.Read(ref _rawActive);
                if (current < MaxRawPool)
                {
                    if (Interlocked.CompareExchange(ref _rawActive, current + 1, current) == current) { return true; }
                    continue;
                }
                var remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0) { return false; }
                var entered = false;
                try
                {
                    Monitor.Enter(_rawWaitGate, ref entered);
                    if (Volatile.Read(ref _rawActive) < MaxRawPool) { continue; }
                    _ = Monitor.Wait(_rawWaitGate, remaining);
                }
                finally { if (entered) { Monitor.Exit(_rawWaitGate); } }
            }
        }
        finally { Interlocked.Decrement(ref _rawWaiters); }
    }

    internal void ReleaseRawSlot()
    {
        Interlocked.Decrement(ref _rawActive);
        if (Volatile.Read(ref _rawWaiters) <= 0) { return; }
        var entered = false;
        try { Monitor.Enter(_rawWaitGate, ref entered); Monitor.Pulse(_rawWaitGate); }
        finally { if (entered) { Monitor.Exit(_rawWaitGate); } }
    }

    internal bool TryPopRawLive([NotNullWhen(true)] out RawHotEntry? entry)
    {
        var start = GetRawPoolStart();
        for (var offset = 0; offset < MaxRawPool; offset++)
        {
            var i = (start + offset) & RawPoolMask;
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
        if (IsRawEntryReusableForReturn(entry)
            && State == HotState.Hot
            && (Volatile.Read(ref _leaseState) & NotHotBit) == 0)
        {
            var start = GetRawPoolStart();
            for (var offset = 0; offset < MaxRawPool; offset++)
            {
                var i = (start + offset) & RawPoolMask;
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

        ReleaseRawSlot();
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

    private static bool IsRawEntryReusableForReturn(RawHotEntry entry) =>
        (entry.DbPtr != 0 || (!entry.Handle.IsInvalid && !entry.Handle.IsClosed))
        && entry.State.CacheSizeKb == SqliteAdapter.CacheSizeKb;

    private static bool IsLiveEntryReusable(LiveConnectionEntry entry) =>
        entry.Connection.State == ConnectionState.Open
        && !entry.Handle.IsInvalid
        && !entry.Handle.IsClosed
        && raw.sqlite3_get_autocommit(entry.Handle) != 0
        && entry.State.CacheSizeKb == SqliteAdapter.CacheSizeKb;

    internal void Touch(long timestamp)
    {
        _lastTouchTick = Environment.TickCount;
        Interlocked.Exchange(ref _lastAccessTimestamp, timestamp);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TouchIfStale(TimeProvider timeProvider)
    {
        var tick = Environment.TickCount;
        if (unchecked((uint)(tick - _lastTouchTick)) >= 1000u)
        {
            _lastTouchTick = tick;
            Interlocked.Exchange(ref _lastAccessTimestamp, timeProvider.GetTimestamp());
            return true;
        }

        return false;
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

    internal SqliteConnection Track(SqliteConnection connection)
    {
        var tracker = new ReaderTracker(this);
        connection.StateChange += tracker.OnStateChange;
        return connection;
    }

    private sealed class ReaderTracker(DbLeaseSlot slot)
    {
        private int _released;

        public void OnStateChange(object? sender, StateChangeEventArgs e)
        {
            if (e.CurrentState == ConnectionState.Closed && Interlocked.Exchange(ref _released, 1) == 0)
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
