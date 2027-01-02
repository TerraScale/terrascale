using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct WalCheckpointFailure(string DatabaseKey, string Detail);

public readonly record struct WalCheckpointReport(
    int Checked,
    int Busy,
    int Failed,
    long WalBytesBefore,
    long WalBytesAfter,
    int Total,
    IReadOnlyList<WalCheckpointFailure> Failures);

public readonly record struct EngineDiagnostics(int OpenDatabases, long TotalDatabaseBytes, long TotalWalBytes);

public readonly record struct DatabaseIntegrityOk(string DatabaseKey);

public readonly record struct DatabaseIntegrityCorrupt(string DatabaseKey, string Detail);

public readonly record struct DatabaseIntegrityMissing(string DatabaseKey);

public readonly union IntegrityCheckOutcome(
    DatabaseIntegrityOk,
    DatabaseIntegrityCorrupt,
    DatabaseIntegrityMissing,
    StorageFailure);

public sealed partial class DocumentEngine
{
    private const long PassiveCheckpointWriteQuietMs = 2_000;
    private const long PassiveCheckpointForceWalBytes = 64L * 1024 * 1024;
    private const long BoundedTruncateQuietWalBytes = 32L * 1024 * 1024;
    private const long BoundedTruncateHardWalBytes = 192L * 1024 * 1024;
    private const long CutWithoutLimitWalBytes = 2 * BoundedTruncateHardWalBytes;
    private static readonly TimeSpan CutLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxCutLimit = TimeSpan.FromSeconds(15);

    public async ValueTask<IntegrityCheckOutcome> CheckIntegrityAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        var path = DatabasePath(databaseKey);
        if (!File.Exists(path))
        {
            return new DatabaseIntegrityMissing(databaseKey);
        }

        if (TakeCleanStop(path) is { } checkedAt)
        {
            _integrityCheckedAt[path] = checkedAt;
            return new DatabaseIntegrityOk(databaseKey);
        }

        var outcome = await SqliteAdapter.QuickCheckAsync(path, cancellationToken).ConfigureAwait(false);
        if (outcome is SqliteIntegrityOk)
        {
            _integrityCheckedAt[path] = timeProvider.GetUtcNow();
        }

        return outcome switch
        {
            SqliteIntegrityOk => new DatabaseIntegrityOk(databaseKey),
            SqliteIntegrityCorrupt corrupt => new DatabaseIntegrityCorrupt(databaseKey, corrupt.Detail),
            SqliteBusy busy => new StorageFailure(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
    }

    public async ValueTask<WalCheckpointReport> CheckpointAllOpenDatabasesAsync(bool truncate, CancellationToken cancellationToken)
    {
        var hot = _hot.Snapshot();
        var total = 0;
        var @checked = 0;
        var busy = 0;
        var failed = 0;
        long walBytesBefore = 0;
        long walBytesAfter = 0;
        List<WalCheckpointFailure>? failures = null;
        var checkpointedAny = false;
        for (var i = 0; i < hot.Count && !cancellationToken.IsCancellationRequested; i++)
        {
            var databaseKey = hot[i].DatabaseKey;
            if (!truncate
                && _hot.Peek(databaseKey) is { } peeked
                && (peeked.State != HotState.Hot
                    || !File.Exists(peeked.Path)
                    || ShouldDeferPassiveCheckpoint(peeked, FileLength($"{peeked.Path}-wal"), Environment.TickCount64)))
            {
                continue;
            }

            if (!truncate && checkpointedAny)
            {
                await Task.Yield();
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }

            if (_hot.TryEnterMaintenanceReader(databaseKey) is not { } slot)
            {
                continue;
            }

            if (slot.State != HotState.Hot || !File.Exists(slot.Path))
            {
                slot.ExitReader();
                continue;
            }

            var walPath = $"{slot.Path}-wal";
            var before = FileLength(walPath);
            var nowTick = Environment.TickCount64;
            if (!truncate && ShouldDeferPassiveCheckpoint(slot, before, nowTick))
            {
                slot.ExitReader();
                continue;
            }

            var boundedTruncate = !truncate && ShouldBoundedTruncate(slot, before, nowTick);
            var isQuiet = !slot.IsGroupLeaderActive
                && slot.GroupWrites.IsEmpty
                && (slot.LastWriteTick == 0 || (nowTick - slot.LastWriteTick) >= PassiveCheckpointWriteQuietMs);
            var tryIncrementalVacuum = !truncate && !boundedTruncate && isQuiet;
            checkpointedAny = true;
            var outcome = (truncate ? null : CheckpointOnKeptConnection(slot, tryIncrementalVacuum))
                ?? await CheckpointOnOpenedConnectionAsync(slot, truncate, tryIncrementalVacuum, cancellationToken).ConfigureAwait(false);
            if (boundedTruncate)
            {
                outcome = await CutWhileWritersWaitAsync(databaseKey, before, outcome, cancellationToken).ConfigureAwait(false);
            }

            if (outcome is SqliteStorageFailure && (slot.State != HotState.Hot || !File.Exists(slot.Path)))
            {
                continue;
            }

            var after = FileLength(walPath);
            total++;
            walBytesBefore += before;
            walBytesAfter += after;
            switch (outcome)
            {
                case SqliteCheckpointed done:
                    @checked++;
                    if (!done.Complete)
                    {
                        busy++;
                    }
                    break;
                case SqliteBusy:
                    busy++;
                    break;
                case SqliteStorageFailure failure:
                    failed++;
                    (failures ??= []).Add(new WalCheckpointFailure(databaseKey, failure.Detail));
                    break;
            }
        }

        return new WalCheckpointReport(
            @checked,
            busy,
            failed,
            walBytesBefore,
            walBytesAfter,
            total,
            failures is null ? [] : failures);
    }

    public EngineDiagnostics GetEngineDiagnostics()
    {
        var paths = _hot.SnapshotPaths();
        long databaseBytes = 0;
        long walBytes = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            databaseBytes += FileLength(paths[i]);
            walBytes += FileLength($"{paths[i]}-wal");
        }

        return new EngineDiagnostics(paths.Count, databaseBytes, walBytes);
    }

    private static bool ShouldDeferPassiveCheckpoint(DbLeaseSlot slot, long walBytes, long nowTick)
    {
        if (walBytes <= 0)
        {
            return true;
        }

        if (walBytes >= PassiveCheckpointForceWalBytes)
        {
            return false;
        }

        var lastWriteTick = slot.LastWriteTick;
        return lastWriteTick != 0 && (nowTick - lastWriteTick) < PassiveCheckpointWriteQuietMs;
    }

    private static bool ShouldBoundedTruncate(DbLeaseSlot slot, long walBytes, long nowTick)
    {
        if (walBytes >= BoundedTruncateHardWalBytes)
        {
            return true;
        }

        if (walBytes < BoundedTruncateQuietWalBytes)
        {
            return false;
        }

        var lastWriteTick = slot.LastWriteTick;
        return lastWriteTick == 0 || (nowTick - lastWriteTick) >= PassiveCheckpointWriteQuietMs;
    }

    private async ValueTask<SqliteCheckpointOutcome> CutWhileWritersWaitAsync(
        string databaseKey,
        long walBytes,
        SqliteCheckpointOutcome copied,
        CancellationToken cancellationToken)
    {
        await using var gate = (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        if (_hot.TryEnterMaintenanceReader(databaseKey) is not { } slot)
        {
            return copied;
        }

        if (slot.State != HotState.Hot || !File.Exists(slot.Path))
        {
            slot.ExitReader();
            return copied;
        }

        var opened = await OpenExistingTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await CutAsync(conn, walBytes, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => busy,
            SqliteStorageFailure when slot.State != HotState.Hot || !File.Exists(slot.Path) => copied,
            SqliteStorageFailure failure => failure,
        };
    }

    private async ValueTask<SqliteCheckpointOutcome> CutAsync(SqliteConnection conn, long walBytes, CancellationToken cancellationToken)
    {
        await using (conn.ConfigureAwait(false))
        {
            using var limit = new CancellationTokenSource(walBytes >= CutWithoutLimitWalBytes ? MaxCutLimit : CutLimit, timeProvider);
            using var stop = limit.Token.Register(() => raw.sqlite3_interrupt(conn.Handle));
            var outcome = await SqliteAdapter.CheckpointBoundedTruncateAsync(conn, cancellationToken).ConfigureAwait(false);
            return outcome is SqliteStorageFailure && limit.IsCancellationRequested
                ? new SqliteBusy("The cut of the write-ahead log took too long and is tried again.")
                : outcome;
        }
    }

    private static async ValueTask<SqliteCheckpointOutcome> CheckpointOnOpenedConnectionAsync(
        DbLeaseSlot slot,
        bool truncate,
        bool tryIncrementalVacuum,
        CancellationToken cancellationToken) =>
        await OpenExistingTrackedAsync(slot, cancellationToken).ConfigureAwait(false) switch
        {
            SqliteConnection conn => await CheckpointConnectionAsync(conn, truncate, tryIncrementalVacuum, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => busy,
            SqliteStorageFailure failure => failure,
        };

    private static async ValueTask<SqliteCheckpointOutcome> CheckpointConnectionAsync(
        SqliteConnection conn,
        bool truncate,
        bool tryIncrementalVacuum,
        CancellationToken cancellationToken)
    {
        await using (conn.ConfigureAwait(false))
        {
            var outcome = await SqliteAdapter.CheckpointAsync(conn, truncate, cancellationToken).ConfigureAwait(false);
            if (tryIncrementalVacuum
                && outcome is SqliteCheckpointed { Complete: true }
                && conn.State == System.Data.ConnectionState.Open
                && conn.Handle is { IsInvalid: false, IsClosed: false } handle)
            {
                TryIncrementalVacuumRaw(handle);
            }

            return outcome;
        }
    }

    private static long FileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
