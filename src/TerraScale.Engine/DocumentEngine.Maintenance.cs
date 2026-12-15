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
    private const long PassiveCheckpointForceWalBytes = 16L * 1024 * 1024;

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
            if (!truncate && ShouldDeferPassiveCheckpoint(slot, before, Environment.TickCount64))
            {
                slot.ExitReader();
                continue;
            }

            checkpointedAny = true;
            var opened = await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
            var outcome = opened switch
            {
                SqliteConnection conn => await CheckpointConnectionAsync(conn, truncate, cancellationToken).ConfigureAwait(false),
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

    private static async ValueTask<SqliteCheckpointOutcome> CheckpointConnectionAsync(SqliteConnection conn, bool truncate, CancellationToken cancellationToken)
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
