using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DatabaseAbsent(string DatabaseKey);

internal readonly union OpenExistingOutcome(SqliteConnection, DatabaseAbsent, SqliteBusy, SqliteStorageFailure);

internal struct HotConnectionScope : IDisposable
{
    private LiveConnectionEntry? _liveEntry;
    private SqliteConnection? _connection;
    private DbLeaseSlot? _slot;

    internal HotConnectionScope(LiveConnectionEntry entry, DbLeaseSlot slot)
    {
        _liveEntry = entry;
        _connection = entry.Connection;
        _slot = slot;
    }

    internal HotConnectionScope(SqliteConnection connection)
    {
        _connection = connection;
    }

    public readonly SqliteConnection Connection => _connection!;

    public readonly DbLeaseSlot? Slot => _slot;

    public void Dispose()
    {
        var live = _liveEntry;
        _liveEntry = null;
        var conn = _connection;
        _connection = null;
        var slot = _slot;
        _slot = null;
        if (live is not null && slot is not null)
        {
            slot.ReturnLive(live);
        }
        else
        {
            conn?.Dispose();
        }
    }
}

internal readonly union HotOpenOutcome(HotConnectionScope, SqliteBusy, SqliteStorageFailure);

internal readonly union HotOpenExistingOutcome(HotConnectionScope, DatabaseAbsent, SqliteBusy, SqliteStorageFailure);

internal readonly record struct ReadScope(SqliteConnection Conn, SqliteTransaction? Tx, CancellationToken Token);

internal readonly struct HotConnLease(DbLeaseSlot slot, LiveConnectionEntry entry) : IDisposable
{
    private readonly LiveConnectionEntry _entry = entry;

    public DbLeaseSlot Slot { get; } = slot;

    public SqliteConnection Connection => _entry.Connection;

    public sqlite3 Handle => _entry.Handle;

    public RawHandleState State => _entry.State;

    public void Dispose() => Slot.ReturnLive(_entry);
}

internal readonly struct FastRawLease(DbLeaseSlot slot, RawHotEntry entry) : IDisposable
{
    private readonly RawHotEntry _entry = entry;

    public DbLeaseSlot Slot { get; } = slot;

    public sqlite3 Handle => _entry.Handle;

    public RawHandleState State => _entry.State;

    public nint DbPtr => _entry.DbPtr;

    public void Dispose() => Slot.ReturnRawLive(_entry);
}

internal readonly struct DedicatedRawWriterLease(DbLeaseSlot slot, RawHotEntry entry) : IDisposable
{
    private readonly RawHotEntry _entry = entry;

    public DbLeaseSlot Slot { get; } = slot;

    public sqlite3 Handle => _entry.Handle;

    public RawHandleState State => _entry.State;

    public nint DbPtr => _entry.DbPtr;

    public void Dispose() => Slot.ReturnDedicatedWriter(_entry);
}

public sealed partial class DocumentEngine
{
    private static readonly long ReadCommandTimeoutTicks = (long)(SqliteAdapter.ReadCommandTimeout.TotalSeconds * Stopwatch.Frequency);

    private ValueTask<HotOpenOutcome> OpenHotLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<HotOpenOutcome>(cancellationToken);
        }

        if (_hot.TryEnterReader(databaseKey) is { } hotSlot)
        {
            if (TryPopOrOpenLive(hotSlot, out var entry))
            {
                return ValueTask.FromResult<HotOpenOutcome>(new HotConnectionScope(entry, hotSlot));
            }

            return OpenColdOrFallbackLockedAsync(hotSlot, databaseKey, cancellationToken);
        }

        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<HotOpenOutcome>(InvalidDatabaseKey(databaseKey));
        }

        return OpenColdOrFallbackLockedAsync(null, databaseKey, cancellationToken);
    }

    private async ValueTask<HotOpenOutcome> OpenColdOrFallbackLockedAsync(
        DbLeaseSlot? hotSlot,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        var opened = hotSlot is not null
            ? await OpenTrackedAsync(hotSlot, cancellationToken).ConfigureAwait(false)
            : await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => new HotConnectionScope(conn),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private ValueTask<HotOpenExistingOutcome> OpenHotExistingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<HotOpenExistingOutcome>(cancellationToken);
        }

        if (_hot.TryEnterReader(databaseKey) is { } hotSlot)
        {
            if (TryPopOrOpenLive(hotSlot, out var entry))
            {
                return ValueTask.FromResult<HotOpenExistingOutcome>(new HotConnectionScope(entry, hotSlot));
            }

            return OpenColdOrFallbackExistingAsync(hotSlot, databaseKey, cancellationToken);
        }

        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<HotOpenExistingOutcome>(new DatabaseAbsent(databaseKey));
        }

        return OpenColdOrFallbackExistingAsync(null, databaseKey, cancellationToken);
    }

    private async ValueTask<HotOpenExistingOutcome> OpenColdOrFallbackExistingAsync(
        DbLeaseSlot? hotSlot,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        if (hotSlot is not null)
        {
            var fallback = await OpenTrackedAsync(hotSlot, cancellationToken).ConfigureAwait(false);
            return fallback switch
            {
                SqliteConnection conn => new HotConnectionScope(conn),
                SqliteBusy b => b,
                SqliteStorageFailure f => f,
            };
        }

        var opened = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => new HotConnectionScope(conn),
            DatabaseAbsent absent => absent,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static bool TryPopOrOpenLive(DbLeaseSlot slot, [NotNullWhen(true)] out LiveConnectionEntry? entry) =>
        slot.TryPopLive(out entry) || SqliteAdapter.TryOpenPooledLive(slot.ConnectionString, slot.Path, out entry);

    private bool TryRentHotConnection(string databaseKey, out HotConnLease lease)
    {
        if (_hot.TryEnterReader(databaseKey) is { } slot)
        {
            if (TryPopOrOpenLive(slot, out var entry))
            {
                lease = new HotConnLease(slot, entry);
                return true;
            }

            slot.ExitReader();
        }

        lease = default;
        return false;
    }

    private bool TryRentFastRawHandle(string databaseKey, out FastRawLease lease)
    {
        if (_hot.TryEnterReader(databaseKey) is { } slot)
        {
            if (slot.Catalog is not null && slot.TryAcquireRawSlot())
            {
                if (slot.TryPopRawLive(out var entry))
                {
                    lease = new FastRawLease(slot, entry);
                    return true;
                }

                if (SqliteAdapter.TryOpenHotRawLive(slot.Path, slot.SchemaVersion, out var opened))
                {
                    lease = new FastRawLease(slot, opened);
                    return true;
                }

                slot.ReleaseRawSlot();
            }

            slot.ExitReader();
        }

        lease = default;
        return false;
    }

    internal static bool TryRentDedicatedRawWriter(DbLeaseSlot slot, out DedicatedRawWriterLease lease)
    {
        if (slot.TakeDedicatedWriter() is { } entry)
        {
            lease = new DedicatedRawWriterLease(slot, entry);
            return true;
        }

        if (SqliteAdapter.TryOpenHotRawLive(slot.Path, slot.SchemaVersion, out var opened))
        {
            lease = new DedicatedRawWriterLease(slot, opened);
            return true;
        }

        lease = default;
        return false;
    }

    internal bool BeginFastDeadline(sqlite3 handle, RawHandleState? state, TimeSpan budget, CancellationToken cancellationToken = default)
    {
        if (!ReferenceEquals(timeProvider, TimeProvider.System) || state is null)
        {
            return false;
        }

        var budgetTicks = budget == SqliteAdapter.ReadCommandTimeout
            ? ReadCommandTimeoutTicks
            : (long)(budget.TotalSeconds * Stopwatch.Frequency);
        state.BeginDeadline(handle, budgetTicks, cancellationToken);
        return true;
    }

    internal static bool EndFastDeadline(RawHandleState? state) =>
        state?.EndDeadline() ?? false;

    private const string BeginDeferredSql = "BEGIN DEFERRED;";

    internal static bool TryBeginDeferredRaw(sqlite3 db, RawHandleState? state, out StorageFailure failure)
    {
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, BeginDeferredSql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr)
            {
                failure = bErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr));
                return false;
            }

            var rc = pStmt != 0
                ? (state.HasProgressHandler ? NativeSqlite.Step(pStmt) : NativeSqlite.StepFast(pStmt))
                : raw.sqlite3_step(stmt);
            var resetOk = rc == raw.SQLITE_DONE && (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
            if (!resetOk)
            {
                SqliteRaw.EvictExclusiveStatement(state, BeginDeferredSql);
                if (rc != raw.SQLITE_DONE)
                {
                    var mapped = SqliteRaw.MapError(db, rc);
                    failure = mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
                    return false;
                }
            }

            failure = default;
            return true;
        }

        if (SqliteRaw.RentStatement(db, state, BeginDeferredSql, out var lease, skipClearBindings: true) is { } prepErr)
        {
            failure = prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
            return false;
        }

        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var rc = pStmt != 0 ? NativeSqlite.Step(pStmt) : raw.sqlite3_step(stmt);
            if (rc != raw.SQLITE_DONE)
            {
                var mapped = SqliteRaw.MapError(db, rc);
                failure = mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
                return false;
            }

            wasReset = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
            healthy = wasReset;
            failure = default;
            return true;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    internal static bool TryExecuteScalarInt64NamedRaw(
        sqlite3 db,
        RawHandleState? state,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        out long value,
        out StorageFailure failure)
    {
        value = 0;
        failure = default;
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: parameters.Count == 0) is { } prepErr)
        {
            failure = prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
            return false;
        }

        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            if (parameters.Count > 0)
            {
                SqliteRaw.BindNamedParameters(stmt, pStmt, parameters);
            }

            var useFastStep = state is { HasProgressHandler: false };
            int rc;
            if (pStmt != 0)
            {
                rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                if (rc == raw.SQLITE_ROW)
                {
                    value = NativeSqlite.ColumnInt64(pStmt, 0);
                    wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                    healthy = wasReset;
                    return true;
                }

                if (rc == raw.SQLITE_DONE)
                {
                    wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                    healthy = wasReset;
                    return true;
                }
            }
            else
            {
                rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    value = raw.sqlite3_column_int64(stmt, 0);
                    wasReset = raw.sqlite3_reset(stmt) == raw.SQLITE_OK;
                    healthy = wasReset;
                    return true;
                }

                if (rc == raw.SQLITE_DONE)
                {
                    wasReset = raw.sqlite3_reset(stmt) == raw.SQLITE_OK;
                    healthy = wasReset;
                    return true;
                }
            }

            var mapped = SqliteRaw.MapError(db, rc);
            failure = mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
            return false;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    internal static bool TryExecuteScalarInt64Utf8ParamRaw(
        sqlite3 db,
        RawHandleState? state,
        string sql,
        ReadOnlySpan<byte> param1Utf8,
        bool isStaticSafe,
        out long value,
        out StorageFailure failure)
    {
        value = 0;
        failure = default;
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr)
            {
                failure = bErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr));
                return false;
            }

            var resetDone = false;
            try
            {
                return StepScalarInt64Utf8(db, stmt, pStmt, param1Utf8, isStaticSafe, useFastStep, out value, out failure, out resetDone);
            }
            finally
            {
                if (!resetDone)
                {
                    SqliteRaw.EvictExclusiveStatement(state, sql);
                }
            }
        }

        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr)
        {
            failure = prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
            return false;
        }

        var healthy = false;
        var wasReset = false;
        try
        {
            var ok = StepScalarInt64Utf8(db, lease.Stmt!, lease.StmtPtr, param1Utf8, isStaticSafe, useFastStep, out value, out failure, out wasReset);
            healthy = ok && wasReset;
            return ok;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    private static bool StepScalarInt64Utf8(
        sqlite3 db,
        sqlite3_stmt stmt,
        nint pStmt,
        ReadOnlySpan<byte> param1Utf8,
        bool isStaticSafe,
        bool useFastStep,
        out long value,
        out StorageFailure failure,
        out bool resetDone)
    {
        value = 0;
        failure = default;
        resetDone = false;
        int rc;
        if (pStmt != 0)
        {
            if (isStaticSafe) { _ = NativeSqlite.BindUtf8Static(pStmt, 1, param1Utf8); }
            else { _ = NativeSqlite.BindUtf8(pStmt, 1, param1Utf8); }
            rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
            if (rc == raw.SQLITE_ROW)
            {
                value = NativeSqlite.ColumnInt64(pStmt, 0);
                resetDone = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                return true;
            }

            if (rc == raw.SQLITE_DONE)
            {
                resetDone = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                return true;
            }
        }
        else
        {
            raw.sqlite3_bind_text(stmt, 1, param1Utf8);
            rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                value = raw.sqlite3_column_int64(stmt, 0);
                resetDone = raw.sqlite3_reset(stmt) == raw.SQLITE_OK;
                return true;
            }

            if (rc == raw.SQLITE_DONE)
            {
                resetDone = raw.sqlite3_reset(stmt) == raw.SQLITE_OK;
                return true;
            }
        }

        var mapped = SqliteRaw.MapError(db, rc);
        failure = mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
        return false;
    }

    private async ValueTask<OpenExistingOutcome> OpenExistingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_hot.TryEnterReader(databaseKey) is { } hotSlot)
        {
            var fastOpened = await OpenTrackedAsync(hotSlot, cancellationToken).ConfigureAwait(false);
            return fastOpened switch
            {
                SqliteConnection conn => conn,
                SqliteBusy b => b,
                SqliteStorageFailure f => f,
            };
        }

        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new DatabaseAbsent(databaseKey);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<OpenExistingOutcome> OpenExistingLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new DatabaseAbsent(databaseKey);
        }

        var hydrated = false;
        if (!DatabaseExists(databaseKey))
        {
            if (Volatile.Read(ref _coldHydrator) is not { } hydrator)
            {
                return new DatabaseAbsent(databaseKey);
            }

            var outcome = await HydrateLockedAsync(databaseKey, DatabasePath(databaseKey), hydrator, cancellationToken).ConfigureAwait(false);
            var stop = outcome switch
            {
                DbHydrated => (OpenExistingOutcome?)null,
                DbNotInColdStore => new DatabaseAbsent(databaseKey),
                StorageFailure f => new SqliteStorageFailure($"Cold database '{databaseKey}' could not be hydrated: {f.Detail}"),
            };
            if (stop is { } stopped)
            {
                return stopped;
            }

            hydrated = true;
        }

        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken, hydratedHint: hydrated).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => conn,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private async ValueTask<T> RunSingleReadAsync<T>(
        HotConnectionScope connScope,
        Func<ReadScope, ValueTask<T>> body,
        Func<StorageFailure, T> fail,
        bool useDeadline,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            if (!useDeadline)
            {
                return await body(new ReadScope(conn, null, cancellationToken)).ConfigureAwait(false);
            }

            return await WithinDeadlineAsync(
                conn,
                SqliteAdapter.ReadCommandTimeout,
                token => body(new ReadScope(conn, null, token)),
                budget => fail(StorageFailure.TimedOut(budget)),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<T> RunReadAsync<T>(
        HotConnectionScope connScope,
        Func<ReadScope, ValueTask<T>> body,
        Func<StorageFailure, T> fail,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            SqliteTransaction tx;
            try
            {
                tx = conn.BeginTransaction(deferred: true);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                return fail(new StorageFailure(ex.Message));
            }

            await using (tx)
            {
                try
                {
                    return await WithinDeadlineAsync(
                        conn,
                        SqliteAdapter.ReadCommandTimeout,
                        token => body(new ReadScope(conn, tx, token)),
                        budget => fail(StorageFailure.TimedOut(budget)),
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                }
            }
        }
    }

    private ValueTask<T> RunSingleReadAsync<T>(
        SqliteConnection conn,
        Func<ReadScope, ValueTask<T>> body,
        Func<StorageFailure, T> fail,
        bool useDeadline,
        CancellationToken cancellationToken) =>
        RunSingleReadAsync(new HotConnectionScope(conn), body, fail, useDeadline, cancellationToken);

    private ValueTask<T> RunReadAsync<T>(
        SqliteConnection conn,
        Func<ReadScope, ValueTask<T>> body,
        Func<StorageFailure, T> fail,
        CancellationToken cancellationToken) =>
        RunReadAsync(new HotConnectionScope(conn), body, fail, cancellationToken);

    private async ValueTask<T> WithinDeadlineAsync<T>(
        SqliteConnection conn,
        TimeSpan budget,
        Func<CancellationToken, ValueTask<T>> body,
        Func<TimeSpan, T> timedOut,
        CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled
            && conn.Handle is { } handle
            && SqliteAdapter.GetPooledHandleState(handle) is { } state
            && BeginFastDeadline(handle, state, budget, cancellationToken))
        {
            var ended = false;
            try
            {
                var result = await body(CancellationToken.None).ConfigureAwait(false);
                ended = true;
                return EndFastDeadline(state) ? timedOut(budget) : result;
            }
            catch (OperationCanceledException)
            {
                ended = true;
                if (EndFastDeadline(state))
                {
                    return timedOut(budget);
                }

                throw;
            }
            finally
            {
                if (!ended)
                {
                    EndFastDeadline(state);
                }
            }
        }

        using var deadline = new CommandDeadline(conn, budget, timeProvider, cancellationToken);
        try
        {
            var result = await body(deadline.Token).ConfigureAwait(false);
            return deadline.Expired && !cancellationToken.IsCancellationRequested ? timedOut(budget) : result;
        }
        catch (OperationCanceledException) when (deadline.Expired && !cancellationToken.IsCancellationRequested)
        {
            return timedOut(budget);
        }
    }
}
