using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct WalCheckpointReport(int Checked, int Busy, int Failed, long WalBytesBefore, long WalBytesAfter);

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
        var report = new WalCheckpointReport(0, 0, 0, 0, 0);
        var checkpointedAny = false;
        for (var i = 0; i < hot.Count && !cancellationToken.IsCancellationRequested; i++)
        {
            if (!truncate
                && _hot.Peek(hot[i].DatabaseKey) is { } peeked
                && ShouldDeferPassiveCheckpoint(peeked, FileLength($"{peeked.Path}-wal"), Environment.TickCount64))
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

            if (_hot.TryEnterMaintenanceReader(hot[i].DatabaseKey) is not { } slot)
            {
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
            checkpointedAny = true;
            var outcome = (truncate ? null : CheckpointOnKeptConnection(slot))
                ?? await CheckpointOnOpenedConnectionAsync(slot, truncate, cancellationToken).ConfigureAwait(false);
            if (boundedTruncate)
            {
                outcome = await CutWhileWritersWaitAsync(hot[i].DatabaseKey, before, outcome, cancellationToken).ConfigureAwait(false);
            }

            var after = FileLength(walPath);
            report = outcome switch
            {
                SqliteCheckpointed done => report with
                {
                    Checked = report.Checked + 1,
                    Busy = report.Busy + (done.Complete ? 0 : 1),
                    WalBytesBefore = report.WalBytesBefore + before,
                    WalBytesAfter = report.WalBytesAfter + after,
                },
                SqliteBusy => report with
                {
                    Busy = report.Busy + 1,
                    WalBytesBefore = report.WalBytesBefore + before,
                    WalBytesAfter = report.WalBytesAfter + after,
                },
                SqliteStorageFailure => report with
                {
                    Failed = report.Failed + 1,
                    WalBytesBefore = report.WalBytesBefore + before,
                    WalBytesAfter = report.WalBytesAfter + after,
                },
            };
        }

        return report;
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

        return await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false) switch
        {
            SqliteConnection conn => await CutAsync(conn, walBytes, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => busy,
            SqliteStorageFailure failure => failure,
        };
    }

    private async ValueTask<SqliteCheckpointOutcome> CutAsync(SqliteConnection conn, long walBytes, CancellationToken cancellationToken)
    {
        await using (conn.ConfigureAwait(false))
        {
            using var limit = new CancellationTokenSource(walBytes >= CutWithoutLimitWalBytes ? Timeout.InfiniteTimeSpan : CutLimit, timeProvider);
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
        CancellationToken cancellationToken) =>
        await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false) switch
        {
            SqliteConnection conn => await CheckpointConnectionAsync(conn, truncate, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => busy,
            SqliteStorageFailure failure => failure,
        };

    private static async ValueTask<SqliteCheckpointOutcome> CheckpointConnectionAsync(
        SqliteConnection conn,
        bool truncate,
        CancellationToken cancellationToken)
    {
        await using (conn.ConfigureAwait(false))
        {
            return await SqliteAdapter.CheckpointAsync(conn, truncate, cancellationToken).ConfigureAwait(false);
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
