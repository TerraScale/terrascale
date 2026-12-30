using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        State.DisposeAllStatements();
        State.DbPtr = 0;
        if (_dbAdded) { _dbAdded = false; Handle.DangerousRelease(); }
        Handle.Dispose();
    }
}

public sealed partial class DbLeaseSlot
{
    private const int NotHotBit = 1 << 30;
    private const int ReaderCountMask = NotHotBit - 1;
    private const int MaxRawPool = 64;
    private const int RawPoolMask = MaxRawPool - 1;
    private const int RawSlotContendedSpins = 16;
    private const int MaxLiveOverflow = 3;

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct PaddedCounters
    {
        [FieldOffset(64)] public int LeaseState;
        [FieldOffset(68)] public int RawActive;
        [FieldOffset(72)] public int LastTouchTick;
        [FieldOffset(80)] public long LastAccessTimestamp;
        [FieldOffset(128)] public long LastWriteTick;
        [FieldOffset(136)] public long LastGroupBatchTick;
        [FieldOffset(144)] public int LastGroupBatchSize;
        [FieldOffset(148)] public int GroupLeaderActive;
        [FieldOffset(192)] public long LocalMaxSeq;
        [FieldOffset(200)] public long LocalMaxHlc;
        [FieldOffset(208)] public long WriteEpoch;
    }

    [ThreadStatic]
    private static int _rawPoolStartPlusOne;

    private PaddedCounters _counters;
    private int _state = (int)HotState.Unknown;
    private long _diskBytes;
    private long _restoreEpoch;
    private CompiledSchemaCatalog? _catalog;
    private int _schemaVersion;
    private readonly Lock _catalogLock = new();
    private int _displacedUniquesState;
    private int _deferredOpsState;
    private LiveConnectionEntry? _fastLive;
    private readonly LiveConnectionEntry?[] _overflowPool = new LiveConnectionEntry?[MaxLiveOverflow];
    private int _overflowCount;
    private readonly Lock _poolLock = new();
    private readonly RawHotEntry?[] _rawPool = new RawHotEntry?[MaxRawPool];
    private RawHotEntry? _rawWriter;
    private KeyedGatePool.GateEntry? _pinnedGate;
    private KeyedGatePool? _deferredUnpinGates;
    private CollectionHistoryCache? _collectionHistories;
    private string? _localOriginNode;
    private ConcurrentDictionary<string, (long MaxSeq, long MaxHlc)>? _originWatermarks;
    private readonly Lock _tombstoneLock = new();
    private ConcurrentDictionary<string, DatabaseTombstone>? _tombstones;
    private long _tombstoneVersion;
    private CleanHydratedBaseline? _cleanHydrated;

    internal readonly ConcurrentQueue<PendingGroupWrite> GroupWrites = new();

    internal DbLeaseSlot(string databaseKey, string path)
    {
        _counters.LeaseState = NotHotBit;
        DatabaseKey = databaseKey;
        Path = path;
        ConnectionString = SqliteAdapter.BuildPooledConnectionString(path);
    }

    public string DatabaseKey { get; }
    public string Path { get; }
    internal string ConnectionString { get; }
    public HotState State { get => (HotState)Volatile.Read(ref _state); internal set => Volatile.Write(ref _state, (int)value); }
    public int ActiveReaders => Volatile.Read(ref _counters.LeaseState) & ReaderCountMask;
    public long LastAccessTimestamp => Interlocked.Read(ref _counters.LastAccessTimestamp);
    public long DiskBytes => Interlocked.Read(ref _diskBytes);
    public long RestoreEpoch => Interlocked.Read(ref _restoreEpoch);
    internal long WriteEpoch => Volatile.Read(ref _counters.WriteEpoch);
    internal long BumpWriteEpoch() => Interlocked.Increment(ref _counters.WriteEpoch);
    internal void SeedWriteEpoch(long floor) => UpdateMax(ref _counters.WriteEpoch, floor);
    internal LinkedListNode<DbLeaseSlot>? Node { get; set; }
    internal KeyedGatePool.GateEntry? PinnedGate => Volatile.Read(ref _pinnedGate);
    internal bool TrySetPinnedGate(KeyedGatePool.GateEntry gate) => Interlocked.CompareExchange(ref _pinnedGate, gate, null) is null;
    internal KeyedGatePool.GateEntry? TakePinnedGate() => Interlocked.Exchange(ref _pinnedGate, null);

    internal void RequestUnpinWhenDrained(KeyedGatePool gates)
    {
        Interlocked.Exchange(ref _deferredUnpinGates, gates);
        TryUnpinIfDrained();
    }

    private void TryUnpinIfDrained()
    {
        var state = Volatile.Read(ref _counters.LeaseState);
        if ((state & NotHotBit) != 0 && (state & ReaderCountMask) == 0 && Volatile.Read(ref _deferredUnpinGates) is { } gates && TakePinnedGate() is { } gate)
        {
            gates.UnpinEntry(DatabaseKey, gate);
        }
    }

    internal CompiledSchemaCatalog? Catalog => Volatile.Read(ref _catalog);
    internal int SchemaVersion => Volatile.Read(ref _schemaVersion);
    internal int DisplacedUniquesState => Volatile.Read(ref _displacedUniquesState);
    internal DeferredOpsState DeferredOpsState => (DeferredOpsState)Volatile.Read(ref _deferredOpsState);
    internal ConcurrentDictionary<string, DatabaseTombstone>? Tombstones => Volatile.Read(ref _tombstones);
    internal long TombstoneVersion => Interlocked.Read(ref _tombstoneVersion);
    internal CleanHydratedBaseline? CleanHydrated => Volatile.Read(ref _cleanHydrated);
    internal void SetCleanHydrated(CleanHydratedBaseline? baseline) => Volatile.Write(ref _cleanHydrated, baseline);
    internal CollectionHistoryCache? CollectionHistories { get => Volatile.Read(ref _collectionHistories); set => Volatile.Write(ref _collectionHistories, value); }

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

    internal void TryInstallCatalog(int expectedVersion, CompiledSchemaCatalog catalog)
    {
        lock (_catalogLock)
        {
            if (_schemaVersion == expectedVersion)
            {
                Volatile.Write(ref _catalog, catalog);
            }
        }
    }

    internal void InvalidateCatalog()
    {
        lock (_catalogLock)
        {
            Volatile.Write(ref _catalog, null);
            Volatile.Write(ref _schemaVersion, _schemaVersion + 1);
        }

        CancelPendingGroupWrites();
    }

    internal bool IsGroupLeaderActive => Volatile.Read(ref _counters.GroupLeaderActive) != 0;

    internal long LastWriteTick => Volatile.Read(ref _counters.LastWriteTick);

    internal void TouchWrite() => Volatile.Write(ref _counters.LastWriteTick, Environment.TickCount64);

    internal void RecordGroupBatchSize(int batchSize)
    {
        if (batchSize > 1)
        {
            Volatile.Write(ref _counters.LastGroupBatchTick, Environment.TickCount64);
        }

        Volatile.Write(ref _counters.LastGroupBatchSize, batchSize);
    }

    internal bool HasRecentGroupPressure(long nowTick, long windowMs) =>
        Volatile.Read(ref _counters.LastGroupBatchSize) > 1
        && (nowTick - Volatile.Read(ref _counters.LastGroupBatchTick)) <= windowMs;

    internal void EnterGroupLeader()
    {
        TouchWrite();
        Interlocked.Exchange(ref _counters.GroupLeaderActive, 1);
    }

    internal void ExitGroupLeader() => Interlocked.Exchange(ref _counters.GroupLeaderActive, 0);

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
            var seq = Volatile.Read(ref _counters.LocalMaxSeq);
            var hlc = Volatile.Read(ref _counters.LocalMaxHlc);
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
            if (UpdateMax(ref _counters.LocalMaxSeq, maxSeq) | UpdateMax(ref _counters.LocalMaxHlc, maxHlc))
            {
                TouchWrite();
            }

            return;
        }

        var map = Volatile.Read(ref _originWatermarks);
        if (map is null)
        {
            var created = new ConcurrentDictionary<string, (long MaxSeq, long MaxHlc)>(StringComparer.Ordinal);
            map = Interlocked.CompareExchange(ref _originWatermarks, created, null) ?? created;
        }

        if (!map.TryGetValue(originNode, out var existing) || maxSeq > existing.MaxSeq || maxHlc > existing.MaxHlc)
        {
            map.AddOrUpdate(
                originNode,
                static (_, next) => next,
                static (_, current, next) => (Math.Max(current.MaxSeq, next.MaxSeq), Math.Max(current.MaxHlc, next.MaxHlc)),
                (MaxSeq: maxSeq, MaxHlc: maxHlc));
            TouchWrite();
        }
    }

    internal void ClearOriginWatermarks()
    {
        Volatile.Write(ref _counters.LocalMaxSeq, 0);
        Volatile.Write(ref _counters.LocalMaxHlc, 0);
        Volatile.Write(ref _localOriginNode, null);
        Volatile.Read(ref _originWatermarks)?.Clear();
        ClearConfirmedRemoteBookmarks();
    }

    private static bool UpdateMax(ref long target, long candidate)
    {
        var current = Volatile.Read(ref target);
        while (candidate > current)
        {
            var prev = Interlocked.CompareExchange(ref target, candidate, current);
            if (prev == current)
            {
                return true;
            }

            current = prev;
        }

        return false;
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

    internal void RemoveTombstone(string databaseKey, long hlc)
    {
        lock (_tombstoneLock)
        {
            _tombstoneVersion++;
            if (_tombstones is { } map && map.TryGetValue(databaseKey, out var existing) && existing.Hlc <= hlc)
            {
                map.TryRemove(databaseKey, out _);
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
        ForgetTransientState();
    }

    internal void ForgetTransientState()
    {
        InvalidateCatalog();
        SetDisplacedUniquesState(0);
        SetDeferredOpsState(DeferredOpsState.Unknown);
        ClearOriginWatermarks();
        ClearTombstones();
        Volatile.Write(ref _collectionHistories, null);
        Volatile.Write(ref _cleanHydrated, null);
        Volatile.Write(ref _counters.LastWriteTick, 0);
        Volatile.Write(ref _counters.LastGroupBatchTick, 0);
        Volatile.Write(ref _counters.LastGroupBatchSize, 0);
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
            && (Volatile.Read(ref _counters.LeaseState) & NotHotBit) == 0)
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
                        && (Volatile.Read(ref _counters.LeaseState) & NotHotBit) == 0)
                    {
                        _overflowPool[_overflowCount++] = entry;
                        pooled = true;
                    }
                }
            }

            if (pooled && (State != HotState.Hot || (Volatile.Read(ref _counters.LeaseState) & NotHotBit) != 0))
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

    internal bool Discarding { get; set; }

    private void Close(LiveConnectionEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        if (Discarding)
        {
            SqliteAdapter.SkipCheckpointOnClose(entry.Handle);
        }

        entry.Connection.Dispose();
    }

    private void Close(RawHotEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        if (Discarding)
        {
            SqliteAdapter.SkipCheckpointOnClose(entry.Handle);
        }

        entry.Dispose();
    }

    internal void DrainLivePool()
    {
        Close(Interlocked.Exchange(ref _fastLive, null));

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

            Close(entry);
        }

        for (var i = 0; i < _rawPool.Length; i++)
        {
            Close(Interlocked.Exchange(ref _rawPool[i], null));
        }

        Close(Interlocked.Exchange(ref _rawWriter, null));
    }

    internal RawHotEntry? TakeDedicatedWriter()
    {
        TouchWrite();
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
        TouchWrite();
        var pooled = false;
        if (IsRawEntryReusableForReturn(entry)
            && State == HotState.Hot
            && (Volatile.Read(ref _counters.LeaseState) & NotHotBit) == 0)
        {
            if (Interlocked.CompareExchange(ref _rawWriter, entry, null) is null)
            {
                pooled = true;
            }

            if (pooled && (State != HotState.Hot || (Volatile.Read(ref _counters.LeaseState) & NotHotBit) != 0))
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
            var current = Volatile.Read(ref _counters.RawActive);
            if (current >= MaxRawPool) { break; }
            if (Interlocked.CompareExchange(ref _counters.RawActive, current + 1, current) == current) { return true; }
        }
        return TryAcquireRawSlotContended();
    }

    private bool TryAcquireRawSlotContended()
    {
        if (Environment.ProcessorCount <= 1) { return false; }

        var spin = new SpinWait();
        for (var i = 0; i < RawSlotContendedSpins; i++)
        {
            spin.SpinOnce(-1);
            while (true)
            {
                var current = Volatile.Read(ref _counters.RawActive);
                if (current >= MaxRawPool) { break; }
                if (Interlocked.CompareExchange(ref _counters.RawActive, current + 1, current) == current) { return true; }
            }
        }

        return false;
    }

    internal void ReleaseRawSlot() => Interlocked.Decrement(ref _counters.RawActive);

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
            && (Volatile.Read(ref _counters.LeaseState) & NotHotBit) == 0)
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

            if (pooled && (State != HotState.Hot || (Volatile.Read(ref _counters.LeaseState) & NotHotBit) != 0))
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
        _counters.LastTouchTick = Environment.TickCount;
        Interlocked.Exchange(ref _counters.LastAccessTimestamp, timestamp);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TouchIfStale(TimeProvider timeProvider)
    {
        var tick = Environment.TickCount;
        if (unchecked((uint)(tick - _counters.LastTouchTick)) >= 1000u)
        {
            _counters.LastTouchTick = tick;
            Interlocked.Exchange(ref _counters.LastAccessTimestamp, timeProvider.GetTimestamp());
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
            var current = Volatile.Read(ref _counters.LeaseState);
            if ((current & NotHotBit) != 0) { return false; }
            if (Interlocked.CompareExchange(ref _counters.LeaseState, current + 1, current) == current) { return true; }
        }
    }

    internal void EnterForAdmit()
    {
        Volatile.Write(ref _deferredUnpinGates, null);
        while (true)
        {
            var current = Volatile.Read(ref _counters.LeaseState);
            var next = (current & ReaderCountMask) + 1;
            if (Interlocked.CompareExchange(ref _counters.LeaseState, next, current) == current) { return; }
        }
    }

    internal bool TryTransitionToEvicting() => Interlocked.CompareExchange(ref _counters.LeaseState, NotHotBit, 0) == 0;

    internal void CancelEvicting() => Interlocked.CompareExchange(ref _counters.LeaseState, 0, NotHotBit);

    internal void MarkNotHot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _counters.LeaseState);
            var next = current | NotHotBit;
            if (next == current || Interlocked.CompareExchange(ref _counters.LeaseState, next, current) == current) { return; }
        }
    }

    internal void ExitReader()
    {
        if (Interlocked.Decrement(ref _counters.LeaseState) == NotHotBit)
        {
            TryUnpinIfDrained();
        }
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
