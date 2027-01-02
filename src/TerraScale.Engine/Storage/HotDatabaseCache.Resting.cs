using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

public sealed partial class HotDatabaseCache
{
    internal ConcurrentQueue<string> LeftTransactions { get; } = new();
}

public sealed partial class DbLeaseSlot
{
    private readonly ConcurrentQueue<string> _leftTransactions;
    private readonly Lock _closingSpares = new();
    private bool _closesSpares;
    private bool _resting;
    private long _writtenBeforeRest;

    internal bool IsResting => Volatile.Read(ref _resting);

    internal bool RestsWithEmptyLog => IsResting && LastWriteTick == Volatile.Read(ref _writtenBeforeRest);

    internal void WakeUp() => Volatile.Write(ref _resting, false);

    internal bool WakesUp()
    {
        WakeUp();
        return true;
    }

    internal bool TryRest(Func<bool> stillQuiet)
    {
        lock (_closingSpares)
        {
            Volatile.Write(ref _closesSpares, true);
            try
            {
                if (!TryTransitionToEvicting())
                {
                    return false;
                }

                try
                {
                    if (!stillQuiet())
                    {
                        return false;
                    }

                    CloseSpareConnections();
                    return true;
                }
                finally
                {
                    CancelEvicting();
                }
            }
            finally
            {
                Volatile.Write(ref _closesSpares, false);
            }
        }
    }

    private bool WaitWhileClosingSpares()
    {
        if (Volatile.Read(ref _closesSpares))
        {
            lock (_closingSpares)
            {
                return true;
            }
        }

        return (Volatile.Read(ref _counters.LeaseState) & NotHotBit) == 0;
    }

    private void CloseSpareConnections()
    {
        var kept = Interlocked.Exchange(ref _rawWriter, null);
        for (var i = 0; i < _rawPool.Length; i++)
        {
            var entry = Interlocked.Exchange(ref _rawPool[i], null);
            if (kept is null)
            {
                kept = entry;
            }
            else
            {
                entry?.Dispose();
            }
        }

        Interlocked.Exchange(ref _fastLive, null)?.Connection.Dispose();
        lock (_poolLock)
        {
            while (_overflowCount > 0)
            {
                _overflowPool[--_overflowCount]?.Connection.Dispose();
                _overflowPool[_overflowCount] = null;
            }
        }

        if (kept is null
            && SqliteAdapter.TryOpenHotRawLive(Path, Volatile.Read(ref _schemaVersion), out kept)
            && raw.sqlite3_exec(kept.Handle, ReadCatalogSql) != raw.SQLITE_OK)
        {
            kept.Dispose();
            kept = null;
        }

        SqliteAdapter.ClearPool(Path);
        if (kept is not null)
        {
            _ = SqliteAdapter.IncrementalVacuumRaw(kept.Handle, 0);
            CutLog(kept.Handle);
            SetDiskBytes(ApproximateDiskBytes(Path));
        }

        if (kept is { ForWrites: true })
        {
            _rawWriter = kept;
        }
        else
        {
            _rawPool[0] = kept;
        }

        Volatile.Write(ref _writtenBeforeRest, LastWriteTick);
        Volatile.Write(ref _resting, true);
    }

    private static long ApproximateDiskBytes(string path)
    {
        try
        {
            var main = new FileInfo(path);
            var wal = new FileInfo($"{path}-wal");
            return (main.Exists ? main.Length : 0) + (wal.Exists ? wal.Length : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void CutLog(sqlite3 db)
    {
        _ = raw.sqlite3_busy_timeout(db, 0);
        _ = raw.sqlite3_exec(db, "PRAGMA incremental_vacuum(128);");
        _ = raw.sqlite3_wal_checkpoint_v2(db, null, raw.SQLITE_CHECKPOINT_TRUNCATE, out _, out _);
        _ = raw.sqlite3_busy_timeout(db, SqliteAdapter.BusyTimeoutMilliseconds);
    }

    private bool EndsLeftTransaction(RawHotEntry entry)
    {
        if (raw.sqlite3_get_autocommit(entry.Handle) != 0)
        {
            return true;
        }

        _leftTransactions.Enqueue(DatabaseKey);
        return raw.sqlite3_exec(entry.Handle, "ROLLBACK;") == raw.SQLITE_OK && raw.sqlite3_get_autocommit(entry.Handle) != 0;
    }

    private bool TryPopKeptWriter([NotNullWhen(true)] out RawHotEntry? entry)
    {
        entry = IsResting ? Interlocked.Exchange(ref _rawWriter, null) : null;
        if (entry is null)
        {
            return false;
        }

        if (IsRawEntryReusable(entry))
        {
            SyncRawSchemaVersion(entry);
            return true;
        }

        entry.Dispose();
        entry = null;
        return false;
    }

    private RawHotEntry? TakeKeptForWrites()
    {
        if (!IsResting || !TryPopRawLive(out var entry))
        {
            return null;
        }

        if (!entry.ForWrites)
        {
            entry.State.ForgetStatements();
            entry.ForWrites = SqliteAdapter.TryPrepareForWrites(entry.Handle);
        }

        if (entry.ForWrites)
        {
            return entry;
        }

        entry.Dispose();
        return null;
    }
}
