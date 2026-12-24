using Microsoft.Data.Sqlite;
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

        var outcome = await SqliteAdapter.QuickCheckAsync(path, cancellationToken).ConfigureAwait(false);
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
            if (!truncate && (ShouldDeferPassiveCheckpoint(slot, before, nowTick) || slot.IsLogUnchangedSinceRestart()))
            {
                slot.ExitReader();
                continue;
            }

            var boundedTruncate = !truncate && ShouldBoundedTruncate(slot, before, nowTick);
            checkpointedAny = true;
            var opened = await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
            var outcome = opened switch
            {
                SqliteConnection conn => await CheckpointConnectionAsync(conn, hot[i].DatabaseKey, slot, truncate, boundedTruncate, cancellationToken).ConfigureAwait(false),
                SqliteBusy busy => busy,
                SqliteStorageFailure failure => failure,
            };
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

    private async ValueTask<SqliteCheckpointOutcome> CheckpointConnectionAsync(
        SqliteConnection conn,
        string databaseKey,
        DbLeaseSlot slot,
        bool truncate,
        bool boundedTruncate,
        CancellationToken cancellationToken)
    {
        await using (conn.ConfigureAwait(false))
        {
            var outcome = boundedTruncate
                ? await SqliteAdapter.CheckpointBoundedTruncateAsync(conn, cancellationToken).ConfigureAwait(false)
                : await SqliteAdapter.CheckpointAsync(conn, truncate, cancellationToken).ConfigureAwait(false);
            if (!truncate && outcome is SqliteCheckpointed { Complete: true })
            {
                RestartLogWhileQuiet(conn, databaseKey, slot);
            }

            return outcome;
        }
    }

    private void RestartLogWhileQuiet(SqliteConnection conn, string databaseKey, DbLeaseSlot slot)
    {
        if (Environment.TickCount64 - slot.LastWriteTick < PassiveCheckpointWriteQuietMs || !_gates.TryAcquireFast(databaseKey, out var gate))
        {
            return;
        }

        using (gate)
        {
            var before = LogMark.Read(slot.Path);
            var restarted = SqliteAdapter.TryRestartLog(conn) ? LogMark.Read(slot.Path) : null;
            slot.RestartedLog = LogMark.SameLog(before, restarted) ? null : restarted;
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
