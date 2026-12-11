using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal enum OpLogStmtSlot { InsertOpLog = 0, UpsertDocVersion = 1, BeginImmediate = 2, Commit = 3, Rollback = 4 }

internal sealed class RawHandleState(int cacheSizeKb, bool isPooled, bool isExclusiveHot = false)
{
    private record struct PinnedStmt(sqlite3_stmt? Stmt, nint Ptr);

    private const int MaxCollectionStmts = 128;

    private readonly Lock _lock = new();
    private PinnedStmt _insertOpLog, _upsertDocVersion, _beginImmediate, _commit, _rollback;
    private string? _mruSql0, _mruSql1, _mruSql2, _mruSql3;
    private PinnedStmt _mruStmt0, _mruStmt1, _mruStmt2, _mruStmt3;
    private Dictionary<string, PinnedStmt>? _collectionStmts;
    private int _opLogGen, _collectionGen;
    private volatile bool _disposed, _deadlineTripped;
    private long _deadlineTimestamp;
    private sqlite3? _registeredDb;
    private int _watchdogIndex = -1;
    private CancellationToken _activeToken;
    private CancellationTokenRegistration _cancelReg;
    private bool _hasCancelReg;

    public int CacheSizeKb = cacheSizeKb;
    public bool IsPooled { get; } = isPooled;
    public bool IsExclusiveHot { get; } = isExclusiveHot;
    public nint DbPtr { get; internal set; }
    public bool HasProgressHandler { get; }
    internal int WatchdogIndex { get => _watchdogIndex; set => _watchdogIndex = value; }

    internal void AttachWatchdogHandle(sqlite3 db)
    {
        lock (NativeDeadlineWatchdog.Gate)
        {
            if (_disposed) { return; }
            Volatile.Write(ref _registeredDb, db); NativeDeadlineWatchdog.RegisterLocked(this);
        }
    }

    public void BeginDeadline(sqlite3 db, long budgetTicks, CancellationToken cancellationToken)
    {
        _deadlineTripped = false; _activeToken = cancellationToken;
        if (Volatile.Read(ref _registeredDb) is null) { AttachWatchdogHandle(db); }
        Volatile.Write(ref _deadlineTimestamp, Math.Max(1L, Stopwatch.GetTimestamp() + budgetTicks));
        if (cancellationToken.CanBeCanceled)
        {
            _cancelReg = cancellationToken.UnsafeRegister(static s => ((RawHandleState)s!).InterruptForCancel(), this);
            _hasCancelReg = true;
        }
    }

    public bool EndDeadline()
    {
        Volatile.Write(ref _deadlineTimestamp, 0);
        if (_hasCancelReg) { _cancelReg.Dispose(); _hasCancelReg = false; }
        _activeToken = default; var tripped = _deadlineTripped; _deadlineTripped = false;
        return tripped;
    }

    public void SetDeadline(long timestamp)
    {
        if (timestamp == 0) { _activeToken = default; }
        _deadlineTripped = false; Volatile.Write(ref _deadlineTimestamp, timestamp);
    }

    public bool IsDeadlineExpired()
    {
        if (_deadlineTripped) { return true; }
        var deadline = Volatile.Read(ref _deadlineTimestamp);
        return deadline > 0 && Stopwatch.GetTimestamp() >= deadline;
    }

    internal void InterruptForCancel()
    {
        lock (NativeDeadlineWatchdog.Gate)
        {
            if (!_disposed && _registeredDb is { IsClosed: false, IsInvalid: false } db && Volatile.Read(ref _deadlineTimestamp) != 0) { TryInterrupt(db); }
        }
    }

    internal bool CheckWatchdog(long nowTimestamp)
    {
        if (_disposed || _registeredDb is not { IsClosed: false, IsInvalid: false } db) { Volatile.Write(ref _registeredDb, null); return false; }
        var dl = Volatile.Read(ref _deadlineTimestamp);
        if (dl > 0)
        {
            if (nowTimestamp >= dl) { _deadlineTripped = true; TryInterrupt(db); }
            else if (_activeToken.IsCancellationRequested) { TryInterrupt(db); }
        }
        return true;
    }

    internal void MarkWatchdogDisposedLocked() { _disposed = true; Volatile.Write(ref _deadlineTimestamp, 0); Volatile.Write(ref _registeredDb, null); }

    private static void TryInterrupt(sqlite3 db) { try { raw.sqlite3_interrupt(db); } catch (ObjectDisposedException) { } }

    internal static void DisposeStmt(sqlite3_stmt? stmt, nint ptr)
    {
        if (stmt is null) { return; }
        if (ptr != 0) { stmt.DangerousRelease(); }
        stmt.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref PinnedStmt OpLogSlotRef(OpLogStmtSlot slot)
    {
        switch (slot)
        {
            case OpLogStmtSlot.InsertOpLog: return ref _insertOpLog;
            case OpLogStmtSlot.UpsertDocVersion: return ref _upsertDocVersion;
            case OpLogStmtSlot.BeginImmediate: return ref _beginImmediate;
            case OpLogStmtSlot.Commit: return ref _commit;
            case OpLogStmtSlot.Rollback: return ref _rollback;
            default: return ref Unsafe.NullRef<PinnedStmt>();
        }
    }

    public sqlite3_stmt? RentOpLog(OpLogStmtSlot slot, out nint ptr, out int generation)
    {
        PinnedStmt rented;
        if (IsExclusiveHot) { rented = RentOpLogCore(slot, out generation); }
        else { lock (_lock) { rented = RentOpLogCore(slot, out generation); } }
        ptr = rented.Ptr; return rented.Stmt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PinnedStmt RentOpLogCore(OpLogStmtSlot slot, out int generation)
    {
        generation = _opLogGen;
        if (_disposed) { return default; }
        ref var field = ref OpLogSlotRef(slot);
        return Unsafe.IsNullRef(ref field) ? default : TakeOpLogSlot(ref field);
    }

    public void ReturnOpLog(OpLogStmtSlot slot, sqlite3_stmt stmt, nint ptr, int generation, bool healthy)
    {
        if (!healthy) { DisposeStmt(stmt, ptr); return; }
        var entry = new PinnedStmt(stmt, ptr);
        bool stored;
        if (IsExclusiveHot) { stored = TryStoreOpLog(slot, entry, generation); }
        else { lock (_lock) { stored = TryStoreOpLog(slot, entry, generation); } }
        if (!stored) { DisposeStmt(stmt, ptr); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryStoreOpLog(OpLogStmtSlot slot, PinnedStmt entry, int generation)
    {
        if (_disposed || generation != _opLogGen) { return false; }
        ref var field = ref OpLogSlotRef(slot);
        if (Unsafe.IsNullRef(ref field) || field.Stmt is not null) { return false; }
        field = entry; return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryPeekOpLogExclusive(OpLogStmtSlot slot, out sqlite3_stmt? stmt, out nint ptr)
    {
        if (_disposed) { stmt = null; ptr = 0; return false; }
        ref var field = ref OpLogSlotRef(slot);
        if (Unsafe.IsNullRef(ref field) || field.Stmt is null) { stmt = null; ptr = 0; return false; }
        stmt = field.Stmt; ptr = field.Ptr; return true;
    }

    internal void StoreOpLogExclusive(OpLogStmtSlot slot, sqlite3_stmt stmt, nint ptr)
    {
        if (_disposed) { return; }
        ref var field = ref OpLogSlotRef(slot);
        if (!Unsafe.IsNullRef(ref field)) { field = new PinnedStmt(stmt, ptr); }
    }

    internal void EvictOpLogExclusive(OpLogStmtSlot slot)
    {
        ref var field = ref OpLogSlotRef(slot);
        if (Unsafe.IsNullRef(ref field)) { return; }
        var entry = TakeOpLogSlot(ref field); DisposeStmt(entry.Stmt, entry.Ptr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryPeekCollectionExclusive(string sql, out sqlite3_stmt? stmt, out nint ptr)
    {
        if (_disposed) { stmt = null; ptr = 0; return false; }
        if (ReferenceEquals(sql, _mruSql0)) { stmt = _mruStmt0.Stmt; ptr = _mruStmt0.Ptr; return stmt is not null; }
        if (ReferenceEquals(sql, _mruSql1)) { stmt = _mruStmt1.Stmt; ptr = _mruStmt1.Ptr; return stmt is not null; }
        if (ReferenceEquals(sql, _mruSql2)) { stmt = _mruStmt2.Stmt; ptr = _mruStmt2.Ptr; return stmt is not null; }
        if (ReferenceEquals(sql, _mruSql3)) { stmt = _mruStmt3.Stmt; ptr = _mruStmt3.Ptr; return stmt is not null; }
        if (string.Equals(sql, _mruSql0, StringComparison.Ordinal)) { stmt = _mruStmt0.Stmt; ptr = _mruStmt0.Ptr; return stmt is not null; }
        if (string.Equals(sql, _mruSql1, StringComparison.Ordinal)) { stmt = _mruStmt1.Stmt; ptr = _mruStmt1.Ptr; return stmt is not null; }
        if (string.Equals(sql, _mruSql2, StringComparison.Ordinal)) { stmt = _mruStmt2.Stmt; ptr = _mruStmt2.Ptr; return stmt is not null; }
        if (string.Equals(sql, _mruSql3, StringComparison.Ordinal)) { stmt = _mruStmt3.Stmt; ptr = _mruStmt3.Ptr; return stmt is not null; }
        if (_collectionStmts is not null && _collectionStmts.TryGetValue(sql, out var d)) { stmt = d.Stmt; ptr = d.Ptr; return stmt is not null; }
        stmt = null; ptr = 0; return false;
    }

    internal void StoreCollectionExclusive(string sql, sqlite3_stmt stmt, nint ptr)
    {
        if (_disposed) { return; }
        var evicted = InsertCollectionMru(sql, new PinnedStmt(stmt, ptr)); DisposeStmt(evicted.Stmt, evicted.Ptr);
    }

    internal void EvictCollectionExclusive(string sql) { var evicted = TakeCollectionEntry(sql); DisposeStmt(evicted.Stmt, evicted.Ptr); }

    public sqlite3_stmt? RentCollection(string sql, out nint ptr, out int generation)
    {
        PinnedStmt rented;
        if (IsExclusiveHot) { rented = RentCollectionCore(sql, out generation); }
        else { lock (_lock) { rented = RentCollectionCore(sql, out generation); } }
        ptr = rented.Ptr; return rented.Stmt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PinnedStmt RentCollectionCore(string sql, out int generation) { generation = _collectionGen; return _disposed ? default : TakeCollectionEntry(sql); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PinnedStmt TakeCollectionEntry(string sql)
    {
        if (ReferenceEquals(sql, _mruSql0)) { return TakeSlot(ref _mruSql0, ref _mruStmt0); }
        if (ReferenceEquals(sql, _mruSql1)) { return TakeSlot(ref _mruSql1, ref _mruStmt1); }
        if (ReferenceEquals(sql, _mruSql2)) { return TakeSlot(ref _mruSql2, ref _mruStmt2); }
        if (ReferenceEquals(sql, _mruSql3)) { return TakeSlot(ref _mruSql3, ref _mruStmt3); }
        if (string.Equals(sql, _mruSql0, StringComparison.Ordinal)) { return TakeSlot(ref _mruSql0, ref _mruStmt0); }
        if (string.Equals(sql, _mruSql1, StringComparison.Ordinal)) { return TakeSlot(ref _mruSql1, ref _mruStmt1); }
        if (string.Equals(sql, _mruSql2, StringComparison.Ordinal)) { return TakeSlot(ref _mruSql2, ref _mruStmt2); }
        if (string.Equals(sql, _mruSql3, StringComparison.Ordinal)) { return TakeSlot(ref _mruSql3, ref _mruStmt3); }
        return _collectionStmts is not null && _collectionStmts.Remove(sql, out var dictStmt) ? dictStmt : default;
    }

    public void ReturnCollection(string sql, sqlite3_stmt stmt, nint ptr, int generation, bool healthy)
    {
        if (!healthy) { DisposeStmt(stmt, ptr); return; }
        var entry = new PinnedStmt(stmt, ptr);
        PinnedStmt toDispose;
        if (IsExclusiveHot) { toDispose = StoreCollectionCore(sql, entry, generation); }
        else { lock (_lock) { toDispose = StoreCollectionCore(sql, entry, generation); } }
        DisposeStmt(toDispose.Stmt, toDispose.Ptr);
    }

    private PinnedStmt StoreCollectionCore(string sql, PinnedStmt entry, int generation)
    {
        if (_disposed || generation != _collectionGen || (!IsExclusiveHot && ContainsMruLocked(sql))) { return entry; }
        return InsertCollectionMru(sql, entry);
    }

    private PinnedStmt InsertCollectionMru(string sql, PinnedStmt entry)
    {
        if (_mruSql0 is null) { _mruSql0 = sql; _mruStmt0 = entry; return default; }
        if (_mruSql1 is null) { _mruSql1 = sql; _mruStmt1 = entry; return default; }
        if (_mruSql2 is null) { _mruSql2 = sql; _mruStmt2 = entry; return default; }
        if (_mruSql3 is null) { _mruSql3 = sql; _mruStmt3 = entry; return default; }
        var evictedSql = _mruSql3; var evictedEntry = _mruStmt3;
        _mruSql3 = _mruSql2; _mruStmt3 = _mruStmt2; _mruSql2 = _mruSql1; _mruStmt2 = _mruStmt1;
        _mruSql1 = _mruSql0; _mruStmt1 = _mruStmt0; _mruSql0 = sql; _mruStmt0 = entry;
        _collectionStmts ??= new Dictionary<string, PinnedStmt>(8, StringComparer.Ordinal);
        return _collectionStmts.Count >= MaxCollectionStmts || !_collectionStmts.TryAdd(evictedSql, evictedEntry) ? evictedEntry : default;
    }

    public void DisposeCollectionStatements()
    {
        PinnedStmt m0, m1, m2, m3;
        Dictionary<string, PinnedStmt>? cols;
        lock (_lock)
        {
            _collectionGen++;
            m0 = TakeSlot(ref _mruSql0, ref _mruStmt0); m1 = TakeSlot(ref _mruSql1, ref _mruStmt1);
            m2 = TakeSlot(ref _mruSql2, ref _mruStmt2); m3 = TakeSlot(ref _mruSql3, ref _mruStmt3);
            cols = _collectionStmts; _collectionStmts = null;
        }
        DisposeCollectionBucket(m0, m1, m2, m3, cols);
    }

    public void DisposeAllStatements()
    {
        NativeDeadlineWatchdog.Unregister(this);
        if (_hasCancelReg) { _cancelReg.Dispose(); _hasCancelReg = false; }
        PinnedStmt s0, s1, s2, s3, s4, m0, m1, m2, m3;
        Dictionary<string, PinnedStmt>? cols;
        lock (_lock)
        {
            _disposed = true; _opLogGen++; _collectionGen++;
            s0 = TakeOpLogSlot(ref _insertOpLog); s1 = TakeOpLogSlot(ref _upsertDocVersion);
            s2 = TakeOpLogSlot(ref _beginImmediate); s3 = TakeOpLogSlot(ref _commit); s4 = TakeOpLogSlot(ref _rollback);
            m0 = TakeSlot(ref _mruSql0, ref _mruStmt0); m1 = TakeSlot(ref _mruSql1, ref _mruStmt1);
            m2 = TakeSlot(ref _mruSql2, ref _mruStmt2); m3 = TakeSlot(ref _mruSql3, ref _mruStmt3);
            cols = _collectionStmts; _collectionStmts = null;
        }
        DisposeStmt(s0.Stmt, s0.Ptr); DisposeStmt(s1.Stmt, s1.Ptr); DisposeStmt(s2.Stmt, s2.Ptr);
        DisposeStmt(s3.Stmt, s3.Ptr); DisposeStmt(s4.Stmt, s4.Ptr);
        DisposeCollectionBucket(m0, m1, m2, m3, cols);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ContainsMruLocked(string sql) =>
        ReferenceEquals(sql, _mruSql0) || ReferenceEquals(sql, _mruSql1)
        || ReferenceEquals(sql, _mruSql2) || ReferenceEquals(sql, _mruSql3)
        || string.Equals(sql, _mruSql0, StringComparison.Ordinal) || string.Equals(sql, _mruSql1, StringComparison.Ordinal)
        || string.Equals(sql, _mruSql2, StringComparison.Ordinal) || string.Equals(sql, _mruSql3, StringComparison.Ordinal);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PinnedStmt TakeOpLogSlot(ref PinnedStmt field) { var e = field; field = default; return e; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PinnedStmt TakeSlot(ref string? mruSql, ref PinnedStmt mruStmt) { var e = mruStmt; mruSql = null; mruStmt = default; return e; }

    private static void DisposeCollectionBucket(PinnedStmt m0, PinnedStmt m1, PinnedStmt m2, PinnedStmt m3, Dictionary<string, PinnedStmt>? cols)
    {
        DisposeStmt(m0.Stmt, m0.Ptr); DisposeStmt(m1.Stmt, m1.Ptr);
        DisposeStmt(m2.Stmt, m2.Ptr); DisposeStmt(m3.Stmt, m3.Ptr);
        if (cols is not null) { foreach (var entry in cols.Values) { DisposeStmt(entry.Stmt, entry.Ptr); } }
    }
}

internal static class NativeDeadlineWatchdog
{
    private const int WatchdogPeriodMs = 25;
    internal static readonly Lock Gate = new();
    private static readonly List<RawHandleState> _states = [];
    private static readonly TimerCallback SweepCallback = static _ => Sweep();
    private static Timer? _timer;
    private static int _sweeping;

    internal static void Register(RawHandleState state) { lock (Gate) { RegisterLocked(state); } }

    internal static void RegisterLocked(RawHandleState state)
    {
        if (state.WatchdogIndex >= 0) { return; }
        state.WatchdogIndex = _states.Count;
        _states.Add(state);
        if (_states.Count == 1) { _timer = new Timer(SweepCallback, null, WatchdogPeriodMs, WatchdogPeriodMs); }
    }

    internal static void Unregister(RawHandleState state)
    {
        Timer? toDispose = null;
        lock (Gate)
        {
            state.MarkWatchdogDisposedLocked();
            if (state.WatchdogIndex >= 0) { toDispose = RemoveAtLocked(state.WatchdogIndex); }
        }
        toDispose?.Dispose();
    }

    private static Timer? RemoveAtLocked(int idx)
    {
        var state = _states[idx];
        var lastIdx = _states.Count - 1;
        if (idx != lastIdx) { var moved = _states[lastIdx]; _states[idx] = moved; moved.WatchdogIndex = idx; }
        _states.RemoveAt(lastIdx);
        state.WatchdogIndex = -1;
        if (_states.Count != 0) { return null; }
        var timer = _timer; _timer = null;
        return timer;
    }

    private static void Sweep()
    {
        if (Interlocked.Exchange(ref _sweeping, 1) != 0) { return; }
        Timer? toDispose = null;
        try
        {
            lock (Gate)
            {
                if (_states.Count == 0) { return; }
                var now = Stopwatch.GetTimestamp();
                for (var i = _states.Count - 1; i >= 0; i--)
                {
                    if (!_states[i].CheckWatchdog(now)) { toDispose ??= RemoveAtLocked(i); }
                }
            }
        }
        finally { Volatile.Write(ref _sweeping, 0); toDispose?.Dispose(); }
    }
}

internal struct CachedStatementLease
{
    private RawHandleState? _state;
    private string? _sql;
    private OpLogStmtSlot _slot;
    private int _generation;
    private bool _isOpLog, _skipClearBindings;
    public sqlite3_stmt? Stmt;
    public nint StmtPtr { get; private set; }

    public CachedStatementLease(RawHandleState? state, sqlite3_stmt stmt, nint stmtPtr, OpLogStmtSlot slot, int generation, bool skipClearBindings = false)
    {
        _state = state; Stmt = stmt; StmtPtr = stmtPtr; _slot = slot;
        _generation = generation; _isOpLog = true; _skipClearBindings = skipClearBindings; _sql = null;
    }

    public CachedStatementLease(RawHandleState? state, sqlite3_stmt stmt, nint stmtPtr, string sql, int generation, bool skipClearBindings = false)
    {
        _state = state; Stmt = stmt; StmtPtr = stmtPtr; _sql = sql;
        _generation = generation; _isOpLog = false; _skipClearBindings = skipClearBindings; _slot = default;
    }

    public void Return(bool healthy, bool alreadyReset = false)
    {
        var stmt = Stmt; var ptr = StmtPtr; Stmt = null; StmtPtr = 0;
        if (stmt is null) { return; }
        var state = _state; _state = null;
        if (state is null || !healthy) { RawHandleState.DisposeStmt(stmt, ptr); return; }
        if (alreadyReset && _skipClearBindings)
        {
            if (_isOpLog) { state.ReturnOpLog(_slot, stmt, ptr, _generation, healthy: true); }
            else { state.ReturnCollection(_sql!, stmt, ptr, _generation, healthy: true); }
            return;
        }
        var resetRc = raw.SQLITE_OK;
        int clearRc;
        if (ptr != 0)
        {
            if (!alreadyReset) { resetRc = NativeSqlite.Reset(ptr); }
            clearRc = _skipClearBindings ? raw.SQLITE_OK : NativeSqlite.ClearBindings(ptr);
        }
        else if (NativeSqlite.IsAvailable)
        {
            var added = false;
            try
            {
                stmt.DangerousAddRef(ref added); var pStmt = stmt.DangerousGetHandle();
                if (!alreadyReset) { resetRc = NativeSqlite.Reset(pStmt); }
                clearRc = _skipClearBindings ? raw.SQLITE_OK : NativeSqlite.ClearBindings(pStmt);
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        else
        {
            if (!alreadyReset) { resetRc = raw.sqlite3_reset(stmt); }
            clearRc = _skipClearBindings ? raw.SQLITE_OK : raw.sqlite3_clear_bindings(stmt);
        }
        var canReuse = resetRc == raw.SQLITE_OK && clearRc == raw.SQLITE_OK;
        if (_isOpLog) { state.ReturnOpLog(_slot, stmt, ptr, _generation, canReuse); }
        else { state.ReturnCollection(_sql!, stmt, ptr, _generation, canReuse); }
    }
}

internal static class SqliteRaw
{
    private const int SqliteBusyCode = 5, SqliteLockedCode = 6, SqliteInterruptCode = 9, SqliteConstraintCode = 19;
    private const int SqliteConstraintUnique = 2067, SqliteConstraintPrimaryKey = 1555, SqliteConstraintForeignKey = 787;
    private const string BeginImmediateSql = "BEGIN IMMEDIATE;", CommitSql = "COMMIT;", RollbackSql = "ROLLBACK;";

    public static sqlite3 GetHandle(SqliteConnection conn) =>
        conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");

    public static SqliteWriteOutcome? Prepare(sqlite3 db, string sql, out sqlite3_stmt stmt)
    {
        var rc = raw.sqlite3_prepare_v2(db, sql, out stmt);
        if (rc == raw.SQLITE_OK) { return null; }
        stmt?.Dispose(); return MapError(db, rc);
    }

    private static nint TryPinForState(RawHandleState state, sqlite3_stmt stmt)
    {
        if (!NativeSqlite.IsAvailable || (!state.IsPooled && !state.IsExclusiveHot)) { return 0; }
        var added = false; stmt.DangerousAddRef(ref added);
        if (!added) { return 0; }
        var ptr = stmt.DangerousGetHandle();
        if (ptr == 0) { stmt.DangerousRelease(); return 0; }
        return ptr;
    }

    public static SqliteWriteOutcome? RentOpLogStatement(sqlite3 db, OpLogStmtSlot slot, string sql, out CachedStatementLease lease) =>
        RentOpLogStatement(db, SqliteAdapter.GetPooledHandleState(db), slot, sql, out lease, skipClearBindings: false);

    public static SqliteWriteOutcome? RentOpLogStatement(sqlite3 db, RawHandleState? state, OpLogStmtSlot slot, string sql, out CachedStatementLease lease, bool skipClearBindings = false)
    {
        if (state is not null)
        {
            var cached = state.RentOpLog(slot, out var cachedPtr, out var generation);
            if (cached is not null) { lease = new CachedStatementLease(state, cached, cachedPtr, slot, generation, skipClearBindings); return null; }
            if (Prepare(db, sql, out var prepared) is { } err) { lease = default; return err; }
            lease = new CachedStatementLease(state, prepared, TryPinForState(state, prepared), slot, generation, skipClearBindings); return null;
        }
        if (Prepare(db, sql, out var direct) is { } prepErr) { lease = default; return prepErr; }
        lease = new CachedStatementLease(null, direct, 0, slot, 0, skipClearBindings); return null;
    }

    public static SqliteWriteOutcome? RentStatement(sqlite3 db, string sql, out CachedStatementLease lease) =>
        RentStatement(db, SqliteAdapter.GetPooledHandleState(db), sql, out lease, skipClearBindings: false);

    public static SqliteWriteOutcome? RentStatement(sqlite3 db, RawHandleState? state, string sql, out CachedStatementLease lease, bool skipClearBindings = false)
    {
        if (state is not null)
        {
            var cached = state.RentCollection(sql, out var cachedPtr, out var generation);
            if (cached is not null) { lease = new CachedStatementLease(state, cached, cachedPtr, sql, generation, skipClearBindings); return null; }
            if (Prepare(db, sql, out var prepared) is { } err) { lease = default; return err; }
            lease = new CachedStatementLease(state, prepared, TryPinForState(state, prepared), sql, generation, skipClearBindings); return null;
        }
        if (Prepare(db, sql, out var direct) is { } prepErr) { lease = default; return prepErr; }
        lease = new CachedStatementLease(null, direct, 0, sql, 0, skipClearBindings); return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SqliteWriteOutcome? BorrowExclusiveStatement(sqlite3 db, RawHandleState state, string sql, out sqlite3_stmt stmt, out nint ptr, bool skipClearBindings = false)
    {
        if (state.TryPeekCollectionExclusive(sql, out var cached, out ptr))
        {
            stmt = cached!;
            if (!skipClearBindings)
            {
                var clearRc = ptr != 0 ? NativeSqlite.ClearBindings(ptr) : ClearBindingsFallback(stmt);
                if (clearRc != raw.SQLITE_OK)
                {
                    var err = MapError(db, clearRc); state.EvictCollectionExclusive(sql);
                    stmt = null!; ptr = 0; return err;
                }
            }
            return null;
        }
        return PrepareAndCacheCollectionExclusive(db, state, sql, out stmt, out ptr);
    }

    private static SqliteWriteOutcome? PrepareAndCacheCollectionExclusive(sqlite3 db, RawHandleState state, string sql, out sqlite3_stmt stmt, out nint ptr)
    {
        if (Prepare(db, sql, out stmt) is { } err) { ptr = 0; return err; }
        ptr = TryPinForState(state, stmt); state.StoreCollectionExclusive(sql, stmt, ptr); return null;
    }

    internal static void EvictExclusiveStatement(RawHandleState state, string sql) => state.EvictCollectionExclusive(sql);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static nint BorrowOpLogPtr(sqlite3 db, RawHandleState state, OpLogStmtSlot slot, string sql, out sqlite3_stmt? stmt, out SqliteWriteOutcome? error)
    {
        if (state.TryPeekOpLogExclusive(slot, out stmt, out var ptr)) { error = null; return ptr; }
        return PrepareAndCacheOpLogExclusive(db, state, slot, sql, out stmt, out error);
    }

    private static nint PrepareAndCacheOpLogExclusive(sqlite3 db, RawHandleState state, OpLogStmtSlot slot, string sql, out sqlite3_stmt? stmt, out SqliteWriteOutcome? error)
    {
        if (Prepare(db, sql, out var prepared) is { } err) { stmt = null; error = err; return 0; }
        var ptr = TryPinForState(state, prepared); state.StoreOpLogExclusive(slot, prepared, ptr);
        stmt = prepared; error = null; return ptr;
    }

    internal static void EvictOpLogSlot(RawHandleState state, OpLogStmtSlot slot) => state.EvictOpLogExclusive(slot);

    private static int ClearBindingsFallback(sqlite3_stmt stmt)
    {
        if (!NativeSqlite.IsAvailable) { return raw.sqlite3_clear_bindings(stmt); }
        var added = false;
        try { stmt.DangerousAddRef(ref added); return NativeSqlite.ClearBindings(stmt.DangerousGetHandle()); }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SqliteWriteOutcome? RunControlStmt(sqlite3 db, RawHandleState? state, OpLogStmtSlot slot, string sql)
    {
        if (state is { IsExclusiveHot: true } && NativeSqlite.IsAvailable)
        {
            var ptr = BorrowOpLogPtr(db, state, slot, sql, out _, out var err);
            if (err is not null) { return err; }
            if (ptr != 0)
            {
                var rc = state.HasProgressHandler ? NativeSqlite.Step(ptr) : NativeSqlite.StepFast(ptr);
                if (rc == raw.SQLITE_DONE)
                {
                    if (NativeSqlite.Reset(ptr) != raw.SQLITE_OK) { state.EvictOpLogExclusive(slot); }
                    return null;
                }
                var mapped = MapError(db, rc); state.EvictOpLogExclusive(slot); return mapped;
            }
        }
        return RunControlStmtSlow(db, state, slot, sql);
    }

    private static SqliteWriteOutcome? RunControlStmtSlow(sqlite3 db, RawHandleState? state, OpLogStmtSlot slot, string sql)
    {
        if (RentOpLogStatement(db, state, slot, sql, out var lease, skipClearBindings: true) is { } prepErr) { return prepErr; }
        var healthy = false; var wasReset = false;
        try { var rc = StepControlStmt(lease.Stmt!, lease.StmtPtr, out healthy, out wasReset); return rc == raw.SQLITE_DONE ? null : MapError(db, rc); }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    public static bool TryBeginImmediateRaw(sqlite3 db, RawHandleState? state, out StorageFailure failure)
    {
        if (RunControlStmt(db, state, OpLogStmtSlot.BeginImmediate, BeginImmediateSql) is { } err) { failure = MapToStorageFailure(err); return false; }
        failure = default; return true;
    }

    public static SqliteWriteOutcome CommitRaw(sqlite3 db, RawHandleState? state) =>
        RunControlStmt(db, state, OpLogStmtSlot.Commit, CommitSql) ?? (SqliteWriteOutcome)0;

    public static void RollbackQuietlyRaw(sqlite3 db, RawHandleState? state)
    {
        try { if (GetAutocommitRaw(db, state) == 0) { _ = RunControlStmt(db, state, OpLogStmtSlot.Rollback, RollbackSql); } }
        catch (SqliteException) { }
        catch (InvalidOperationException) { }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void BindValue(nint pStmt, int index, object? value) => NativeSqlite.BindValue(pStmt, index, value);

    public static void BindValue(sqlite3_stmt stmt, int index, object? value)
    {
        if (NativeSqlite.IsAvailable)
        {
            var added = false;
            try { stmt.DangerousAddRef(ref added); NativeSqlite.BindValue(stmt.DangerousGetHandle(), index, value); }
            finally { if (added) { stmt.DangerousRelease(); } }
            return;
        }
        switch (value)
        {
            case null:
            case DBNull: raw.sqlite3_bind_null(stmt, index); break;
            case string s: raw.sqlite3_bind_text(stmt, index, s); break;
            case long l: raw.sqlite3_bind_int64(stmt, index, l); break;
            case int i: raw.sqlite3_bind_int64(stmt, index, i); break;
            case double d: raw.sqlite3_bind_double(stmt, index, d); break;
            case bool b: raw.sqlite3_bind_int64(stmt, index, b ? 1L : 0L); break;
            case byte[] bytes: raw.sqlite3_bind_blob(stmt, index, bytes); break;
            default: raw.sqlite3_bind_text(stmt, index, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty); break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void BindUtf8(nint pStmt, int index, ReadOnlySpan<byte> utf8) => _ = NativeSqlite.BindUtf8(pStmt, index, utf8);

    public static void BindUtf8(sqlite3_stmt stmt, int index, ReadOnlySpan<byte> utf8)
    {
        if (NativeSqlite.IsAvailable)
        {
            var added = false;
            try { stmt.DangerousAddRef(ref added); _ = NativeSqlite.BindUtf8(stmt.DangerousGetHandle(), index, utf8); }
            finally { if (added) { stmt.DangerousRelease(); } }
            return;
        }
        if (utf8.IsEmpty) { raw.sqlite3_bind_text(stmt, index, string.Empty); return; }
        raw.sqlite3_bind_text(stmt, index, utf8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SqliteWriteOutcome? StepDone(sqlite3 db, nint pStmt) { var rc = NativeSqlite.Step(pStmt); return rc == raw.SQLITE_DONE ? null : MapError(db, rc); }

    public static SqliteWriteOutcome? StepDone(sqlite3 db, sqlite3_stmt stmt) { var rc = StepRaw(stmt); return rc == raw.SQLITE_DONE ? null : MapError(db, rc); }

    private static int StepRaw(sqlite3_stmt stmt)
    {
        if (!NativeSqlite.IsAvailable) { return raw.sqlite3_step(stmt); }
        var added = false;
        try { stmt.DangerousAddRef(ref added); return NativeSqlite.Step(stmt.DangerousGetHandle()); }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StepControlStmt(sqlite3_stmt stmt, nint stmtPtr, out bool healthy, out bool wasReset)
    {
        if (stmtPtr != 0)
        {
            var rc = NativeSqlite.Step(stmtPtr);
            healthy = wasReset = rc == raw.SQLITE_DONE && NativeSqlite.Reset(stmtPtr) == raw.SQLITE_OK;
            return rc;
        }
        if (NativeSqlite.IsAvailable) { var rc = StepAndResetNative(stmt, out var resetOk); healthy = wasReset = resetOk; return rc; }
        var fallbackRc = raw.sqlite3_step(stmt); healthy = fallbackRc == raw.SQLITE_DONE; wasReset = false; return fallbackRc;
    }

    private static int StepAndResetNative(sqlite3_stmt stmt, out bool resetOk)
    {
        var added = false;
        try
        {
            stmt.DangerousAddRef(ref added); var pStmt = stmt.DangerousGetHandle();
            var rc = NativeSqlite.Step(pStmt); resetOk = rc == raw.SQLITE_DONE && NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
            return rc;
        }
        finally { if (added) { stmt.DangerousRelease(); } }
    }

    private static int GetAutocommitRaw(sqlite3 db, RawHandleState? state)
    {
        if (!NativeSqlite.IsAvailable) { return raw.sqlite3_get_autocommit(db); }
        if (state is { DbPtr: > 0 } s) { return NativeSqlite.GetAutocommit(s.DbPtr); }
        var added = false;
        try { db.DangerousAddRef(ref added); return NativeSqlite.GetAutocommit(db.DangerousGetHandle()); }
        finally { if (added) { db.DangerousRelease(); } }
    }

    public static SqliteWriteOutcome MapError(sqlite3 db, int rc)
    {
        var primary = rc & 0xFF;
        var extended = raw.sqlite3_extended_errcode(db);
        var message = raw.sqlite3_errmsg(db).utf8_to_string();
        if (primary is SqliteBusyCode or SqliteLockedCode) { return new SqliteBusy(message); }
        if (primary == SqliteInterruptCode) { return new SqliteStorageFailure($"SQLite statement exceeded the {SqliteAdapter.CommandTimeoutSeconds}s command timeout."); }
        if (extended is SqliteConstraintUnique or SqliteConstraintPrimaryKey) { return new SqliteUniqueViolation(message); }
        if (extended == SqliteConstraintForeignKey) { return new SqliteForeignKeyViolation(message); }
        if (primary == SqliteConstraintCode)
        {
            if (message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)) { return new SqliteUniqueViolation(message); }
            if (message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase)) { return new SqliteForeignKeyViolation(message); }
            return new SqliteConstraintViolation(message);
        }
        return new SqliteStorageFailure(message);
    }

    public static void BindNamedParameters(sqlite3_stmt stmt, nint pStmt, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        if (parameters.Count == 0) { return; }
        if (pStmt != 0)
        {
            for (var i = 0; i < parameters.Count; i++)
            {
                var (name, value) = parameters[i];
                var idx = raw.sqlite3_bind_parameter_index(stmt, name);
                if (idx > 0) { NativeSqlite.BindValue(pStmt, idx, value); }
            }
            return;
        }
        BindNamedParameters(stmt, parameters);
    }

    public static void BindNamedParameters(sqlite3_stmt stmt, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        if (parameters.Count == 0) { return; }
        if (NativeSqlite.IsAvailable)
        {
            var added = false;
            try
            {
                stmt.DangerousAddRef(ref added);
                var pStmt = stmt.DangerousGetHandle();
                if (pStmt != 0) { BindNamedParameters(stmt, pStmt, parameters); return; }
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        for (var i = 0; i < parameters.Count; i++)
        {
            var (name, value) = parameters[i];
            var idx = raw.sqlite3_bind_parameter_index(stmt, name);
            if (idx > 0) { BindValue(stmt, idx, value); }
        }
    }

    public static void BindPositionalParameters(sqlite3_stmt stmt, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        if (parameters.Count == 0) { return; }
        if (NativeSqlite.IsAvailable)
        {
            var added = false;
            try
            {
                stmt.DangerousAddRef(ref added); var pStmt = stmt.DangerousGetHandle();
                for (var i = 0; i < parameters.Count; i++) { NativeSqlite.BindValue(pStmt, i + 1, parameters[i].Value); }
            }
            finally { if (added) { stmt.DangerousRelease(); } }
            return;
        }
        for (var i = 0; i < parameters.Count; i++) { BindValue(stmt, i + 1, parameters[i].Value); }
    }

    private static StorageFailure MapToStorageFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        _ => new StorageFailure(ExtractErrorDetail(outcome)),
    };

    public static string ExtractErrorDetail(SqliteWriteOutcome outcome) => outcome switch
    {
        int => "Unexpected SQLite error.",
        SqliteUniqueViolation u => u.Detail,
        SqliteForeignKeyViolation fk => fk.Detail,
        SqliteConstraintViolation c => c.Detail,
        SqliteBusy b => b.Detail,
        SqliteStorageFailure f => f.Detail,
    };
}
