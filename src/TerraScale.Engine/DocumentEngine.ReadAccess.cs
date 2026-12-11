using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DatabaseAbsent(string DatabaseKey);

internal readonly union OpenExistingOutcome(SqliteConnection, DatabaseAbsent, SqliteBusy, SqliteStorageFailure);

internal struct HotConnectionScope(SqliteConnection connection, DbLeaseSlot? slot, bool pooledInSlot) : IDisposable
{
    private SqliteConnection? _connection = connection;
    private DbLeaseSlot? _slot = slot;
    private readonly bool _pooledInSlot = pooledInSlot;

    public SqliteConnection Connection => _connection!;

    public DbLeaseSlot? Slot => _slot;

    public void Dispose()
    {
        var conn = _connection;
        _connection = null;
        var slot = _slot;
        _slot = null;
        if (conn is null)
        {
            return;
        }

        if (_pooledInSlot && slot is not null)
        {
            slot.ReturnOpenConnection(conn);
            slot.ExitReader();
        }
        else
        {
            conn.Dispose();
        }
    }
}

internal readonly union HotOpenOutcome(HotConnectionScope, SqliteBusy, SqliteStorageFailure);

internal readonly union HotOpenExistingOutcome(HotConnectionScope, DatabaseAbsent, SqliteBusy, SqliteStorageFailure);

internal readonly record struct ReadScope(SqliteConnection Conn, SqliteTransaction? Tx, CancellationToken Token);

public sealed partial class DocumentEngine
{
    private ValueTask<HotOpenOutcome> OpenHotLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<HotOpenOutcome>(InvalidDatabaseKey(databaseKey));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<HotOpenOutcome>(cancellationToken);
        }

        if (_hot.TryEnterReader(databaseKey) is { } hotSlot)
        {
            if (hotSlot.TryRentOpenConnection(out var cached))
            {
                return ValueTask.FromResult<HotOpenOutcome>(new HotConnectionScope(cached, hotSlot, pooledInSlot: true));
            }

            return OpenHotSlotSlowAsync(hotSlot, cancellationToken);
        }

        return OpenColdLockedAsync(databaseKey, cancellationToken);
    }

    private static async ValueTask<HotOpenOutcome> OpenHotSlotSlowAsync(DbLeaseSlot slot, CancellationToken cancellationToken)
    {
        SqliteOpenOutcome opened;
        try
        {
            opened = await SqliteAdapter.OpenPooledAsync(slot.ConnectionString, slot.Path, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            slot.ExitReader();
            throw;
        }

        return opened switch
        {
            SqliteConnection conn => new HotConnectionScope(conn, slot, pooledInSlot: true),
            SqliteBusy b => ExitReaderHot(slot, b),
            SqliteStorageFailure f => ExitReaderHot(slot, f),
        };
    }

    private async ValueTask<HotOpenOutcome> OpenColdLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => new HotConnectionScope(conn, slot: null, pooledInSlot: false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static HotOpenOutcome ExitReaderHot(DbLeaseSlot slot, HotOpenOutcome outcome)
    {
        slot.ExitReader();
        return outcome;
    }

    private ValueTask<HotOpenExistingOutcome> OpenHotExistingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<HotOpenExistingOutcome>(new DatabaseAbsent(databaseKey));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<HotOpenExistingOutcome>(cancellationToken);
        }

        if (_hot.TryEnterReader(databaseKey) is { } hotSlot)
        {
            if (hotSlot.TryRentOpenConnection(out var cached))
            {
                return ValueTask.FromResult<HotOpenExistingOutcome>(new HotConnectionScope(cached, hotSlot, pooledInSlot: true));
            }

            return OpenHotSlotExistingSlowAsync(hotSlot, cancellationToken);
        }

        return OpenColdExistingAsync(databaseKey, cancellationToken);
    }

    private static async ValueTask<HotOpenExistingOutcome> OpenHotSlotExistingSlowAsync(DbLeaseSlot slot, CancellationToken cancellationToken)
    {
        SqliteOpenOutcome opened;
        try
        {
            opened = await SqliteAdapter.OpenPooledAsync(slot.ConnectionString, slot.Path, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            slot.ExitReader();
            throw;
        }

        return opened switch
        {
            SqliteConnection conn => new HotConnectionScope(conn, slot, pooledInSlot: true),
            SqliteBusy b => ExitReaderHotExisting(slot, b),
            SqliteStorageFailure f => ExitReaderHotExisting(slot, f),
        };
    }

    private async ValueTask<HotOpenExistingOutcome> OpenColdExistingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var opened = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => new HotConnectionScope(conn, slot: null, pooledInSlot: false),
            DatabaseAbsent absent => absent,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static HotOpenExistingOutcome ExitReaderHotExisting(DbLeaseSlot slot, HotOpenExistingOutcome outcome)
    {
        slot.ExitReader();
        return outcome;
    }

    private async ValueTask<OpenExistingOutcome> OpenExistingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new DatabaseAbsent(databaseKey);
        }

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

        if (!DatabaseExists(databaseKey))
        {
            if (Volatile.Read(ref _coldHydrator) is null)
            {
                return new DatabaseAbsent(databaseKey);
            }

            var ensured = await EnsureLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            var absent = ensured switch
            {
                DbAlreadyLocal => (OpenExistingOutcome?)null,
                DbHydrated => null,
                DbNotInColdStore => new DatabaseAbsent(databaseKey),
                StorageFailure f => new SqliteStorageFailure(f.Detail),
            };
            if (absent is { } stop)
            {
                return stop;
            }
        }

        var opened = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => conn,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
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

    private async ValueTask<T> RunSingleReadAsync<T>(
        SqliteConnection conn,
        Func<ReadScope, ValueTask<T>> body,
        Func<StorageFailure, T> fail,
        bool useDeadline,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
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
        SqliteConnection conn,
        Func<ReadScope, ValueTask<T>> body,
        Func<StorageFailure, T> fail,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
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

    private async ValueTask<T> WithinDeadlineAsync<T>(
        SqliteConnection conn,
        TimeSpan budget,
        Func<CancellationToken, ValueTask<T>> body,
        Func<TimeSpan, T> timedOut,
        CancellationToken cancellationToken)
    {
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
