using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const long StorageMigrationIncrementalVacuumThresholdPages = 256;
    private const long StorageMigrationVacuumMaxFileBytes = 4L * 1024 * 1024 * 1024;
    private const long StorageMigrationVacuumMaxLiveBytes = 1024L * 1024 * 1024;
    private const long StorageMigrationVacuumHeadroomBytes = 256L * 1024 * 1024;
    private const string StorageMigrationTempStoreFilePragma = "PRAGMA temp_store = FILE;";
    private const string StorageMigrationIncrementalVacuumSql = "PRAGMA incremental_vacuum(0);";

    private async ValueTask<StorageMigrationOutcome> FinalizeStorageMigrationAsync(
        string databaseKey,
        long bytesBefore,
        long rowsCompressed,
        long opLogCompressed,
        long queueCompressed,
        int ftsConverted,
        long totalChanged,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var slot = GetHotMigrationSlot(databaseKey);
        if (slot is null)
        {
            return new StorageMigrationCold(databaseKey);
        }

        var opened = await SqliteAdapter.OpenDirectAsync(slot.Path, cancellationToken).ConfigureAwait(false);
        if (opened is SqliteBusy busy)
        {
            return StorageFailure.Busy(busy.Detail);
        }

        if (opened is SqliteStorageFailure openFailure)
        {
            return new StorageFailure(openFailure.Detail);
        }

        if (opened is not SqliteConnection conn)
        {
            return new StorageFailure("Unexpected database open result during storage migration finalization.");
        }

        await using (conn.ConfigureAwait(false))
        {
            if (conn.State != ConnectionState.Open
                || conn.Handle is not { IsInvalid: false, IsClosed: false } db
                || raw.sqlite3_get_autocommit(db) == 0)
            {
                return new StorageFailure("Database handle was not ready for storage migration finalization.");
            }

            var autoVacuum = ReadPragmaInt64(db, "PRAGMA auto_vacuum;");
            var freelistCount = ReadPragmaInt64(db, "PRAGMA freelist_count;");
            var pageSize = ReadPragmaInt64(db, "PRAGMA page_size;");
            if (pageSize <= 0)
            {
                pageSize = 4_096;
            }

            var dbMainBytes = FileLength(slot.Path);
            var walBytes = FileLength($"{slot.Path}-wal");
            var freelistBytes = Math.Max(0L, freelistCount * pageSize);
            var liveBytes = Math.Max(0L, dbMainBytes - freelistBytes);
            var vacuumed = false;
            var canStamp = true;

            if (dbMainBytes > StorageMigrationVacuumMaxFileBytes || liveBytes > StorageMigrationVacuumMaxLiveBytes)
            {
                if (autoVacuum == 2)
                {
                    _ = RunStorageIncrementalVacuumRaw(db, cancellationToken);
                }
            }
            else
            {
                var hasHeadroom = HasEnoughFreeSpaceForStorageVacuum(slot.Path, liveBytes, walBytes);
                if (autoVacuum != 2)
                {
                    if (!hasHeadroom)
                    {
                        canStamp = false;
                    }
                    else if (RunStorageVacuumRaw(conn, db, LegacyAutoVacuumMigrationSql, cancellationToken) == raw.SQLITE_OK
                        && ReadPragmaInt64(db, "PRAGMA auto_vacuum;") == 2)
                    {
                        vacuumed = true;
                        slot.SetCleanHydrated(null);
                    }
                    else
                    {
                        canStamp = false;
                    }
                }
                else if (totalChanged > 0 && hasHeadroom)
                {
                    if (RunStorageVacuumRaw(conn, db, "VACUUM;", cancellationToken) == raw.SQLITE_OK)
                    {
                        vacuumed = true;
                        slot.SetCleanHydrated(null);
                    }
                    else if (freelistCount > StorageMigrationIncrementalVacuumThresholdPages)
                    {
                        _ = RunStorageIncrementalVacuumRaw(db, cancellationToken);
                    }
                }
                else if (freelistCount > StorageMigrationIncrementalVacuumThresholdPages)
                {
                    _ = RunStorageIncrementalVacuumRaw(db, cancellationToken);
                }
            }

            if (canStamp)
            {
                if (!SqliteAdapter.TryBeginImmediate(conn, out var transaction, out var refused))
                {
                    return refused;
                }

                await using var tx = transaction;
                var failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, StorageMigrationMetaTableSql, [], cancellationToken).ConfigureAwait(false))
                    ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                        conn,
                        tx,
                        StorageMigrationMetaWriteSql,
                        [("@key", StorageFormatVersionMetaKey), ("@value", CurrentStorageFormatVersion.ToString(CultureInfo.InvariantCulture))],
                        cancellationToken).ConfigureAwait(false));
                if (failure is { } writeFailure)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return writeFailure;
                }

                if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
                {
                    return commitFailure;
                }
            }

            if (vacuumed)
            {
                slot.DrainLivePool();
                SqliteAdapter.ClearPool(slot.Path);
            }

            if (canStamp || vacuumed)
            {
                _ = raw.sqlite3_busy_timeout(db, StorageMigrationCheckpointBusyTimeoutMs);
                if ((raw.sqlite3_wal_checkpoint_v2(db, null, raw.SQLITE_CHECKPOINT_TRUNCATE, out _, out _) & 0xFF) != raw.SQLITE_OK)
                {
                    _ = raw.sqlite3_wal_checkpoint_v2(db, null, raw.SQLITE_CHECKPOINT_PASSIVE, out _, out _);
                }
            }

            var bytesAfter = FileLength(slot.Path) + FileLength($"{slot.Path}-wal");
            slot.SetDiskBytes(bytesAfter);
            return new StorageMigrationReport(
                databaseKey,
                false,
                rowsCompressed,
                opLogCompressed,
                queueCompressed,
                ftsConverted,
                vacuumed,
                bytesBefore,
                bytesAfter);
        }
    }

    private static int RunStorageVacuumRaw(SqliteConnection conn, sqlite3 db, string sql, CancellationToken cancellationToken)
    {
        SqliteAdapter.ForgetHandleConfiguration(conn);
        _ = raw.sqlite3_busy_timeout(db, StorageMigrationBusyTimeoutMs);
        _ = raw.sqlite3_exec(db, DisableMmapPragma);
        _ = raw.sqlite3_exec(db, StorageMigrationTempStoreFilePragma);

        int rc;
        using (cancellationToken.Register(static state => raw.sqlite3_interrupt((sqlite3)state!), db))
        {
            rc = raw.sqlite3_exec(db, sql);
        }

        var baseCode = rc & 0xFF;
        if (baseCode == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return baseCode;
    }

    private static int RunStorageIncrementalVacuumRaw(sqlite3 db, CancellationToken cancellationToken)
    {
        _ = raw.sqlite3_busy_timeout(db, StorageMigrationBusyTimeoutMs);
        _ = raw.sqlite3_exec(db, DisableMmapPragma);

        int rc;
        using (cancellationToken.Register(static state => raw.sqlite3_interrupt((sqlite3)state!), db))
        {
            rc = raw.sqlite3_exec(db, StorageMigrationIncrementalVacuumSql);
        }

        var baseCode = rc & 0xFF;
        if (baseCode == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return baseCode;
    }

    private static bool HasEnoughFreeSpaceForStorageVacuum(string dbPath, long liveBytes, long walBytes)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            var requiredDbBytes = checked(liveBytes * 3 + walBytes + StorageMigrationVacuumHeadroomBytes);
            if (new DriveInfo(directory).AvailableFreeSpace <= requiredDbBytes)
            {
                return false;
            }

            var tempPath = Path.GetTempPath();
            if (string.IsNullOrEmpty(tempPath))
            {
                return false;
            }

            var requiredTempBytes = checked(liveBytes + StorageMigrationVacuumHeadroomBytes);
            return new DriveInfo(tempPath).AvailableFreeSpace > requiredTempBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            return false;
        }
    }
}
