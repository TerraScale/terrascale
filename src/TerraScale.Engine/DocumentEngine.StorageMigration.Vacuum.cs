using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;
using TerraScale.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const long StorageMigrationIncrementalVacuumThresholdPages = 256;
    private const long StorageMigrationVacuumHeadroomBytes = 256L * 1024 * 1024;
    private const string StorageMigrationTempStoreFilePragma = "PRAGMA temp_store = FILE;";
    private const string StorageMigrationIncrementalVacuumSql = "PRAGMA incremental_vacuum(0);";
    private const string StorageMigrationVacuumIntoSql = "VACUUM INTO @target;";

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

        var targetPath = slot.Path;
        var shouldVacuumInto = false;
        var opened = await SqliteAdapter.OpenDirectAsync(targetPath, cancellationToken).ConfigureAwait(false);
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

            _ = raw.sqlite3_busy_timeout(db, StorageMigrationCheckpointBusyTimeoutMs);
            _ = raw.sqlite3_wal_checkpoint_v2(db, null, raw.SQLITE_CHECKPOINT_PASSIVE, out _, out _);

            var autoVacuum = ReadPragmaInt64(db, "PRAGMA auto_vacuum;");
            var pageCount = ReadPragmaInt64(db, "PRAGMA page_count;");
            var freelistCount = ReadPragmaInt64(db, "PRAGMA freelist_count;");
            var pageSize = ReadPragmaInt64(db, "PRAGMA page_size;");
            var liveBytes = ComputeStorageLiveBytes(pageCount, freelistCount, pageSize);
            var needsVacuum = autoVacuum != 2
                || totalChanged > 0
                || (pageCount > 0
                    && freelistCount > StorageMigrationIncrementalVacuumThresholdPages
                    && freelistCount <= long.MaxValue / 10
                    && freelistCount * 10 >= pageCount);

            if (needsVacuum && HasEnoughFreeSpaceForVacuumInto(targetPath, liveBytes))
            {
                shouldVacuumInto = true;
            }
            else
            {
                var canStamp = !needsVacuum || autoVacuum == 2;
                if (autoVacuum == 2 && freelistCount > StorageMigrationIncrementalVacuumThresholdPages)
                {
                    _ = RunStorageIncrementalVacuumRaw(db, cancellationToken);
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

                    _ = raw.sqlite3_busy_timeout(db, StorageMigrationCheckpointBusyTimeoutMs);
                    if ((raw.sqlite3_wal_checkpoint_v2(db, null, raw.SQLITE_CHECKPOINT_TRUNCATE, out _, out _) & 0xFF) != raw.SQLITE_OK)
                    {
                        _ = raw.sqlite3_wal_checkpoint_v2(db, null, raw.SQLITE_CHECKPOINT_PASSIVE, out _, out _);
                    }
                }
                else
                {
                    return new StorageFailure($"Insufficient free disk space to compact '{databaseKey}' ({liveBytes} live bytes).");
                }

                var bytesAfterNoVacuum = FileLength(targetPath) + FileLength($"{targetPath}-wal");
                slot.SetDiskBytes(bytesAfterNoVacuum);
                return new StorageMigrationReport(
                    databaseKey,
                    false,
                    rowsCompressed,
                    opLogCompressed,
                    queueCompressed,
                    ftsConverted,
                    false,
                    bytesBefore,
                    bytesAfterNoVacuum);
            }
        }

        if (!shouldVacuumInto)
        {
            return new StorageFailure("Storage migration vacuum state was unexpectedly skipped.");
        }

        var stagedPath = $"{targetPath}.vacuum-{Guid.NewGuid():N}.tmp";
        try
        {
            var stageFailure = await BuildVacuumedStageAsync(targetPath, stagedPath, cancellationToken).ConfigureAwait(false);
            if (stageFailure is { } failed)
            {
                return failed;
            }

            var prepareOutcome = await SqliteAdapter.PrepareStagedConsumeSourceAsync(
                stagedPath,
                PrepareVacuumedTargetAsync,
                timeProvider,
                cancellationToken).ConfigureAwait(false);
            switch (prepareOutcome)
            {
                case SqliteBusy prepareBusy:
                    return StorageFailure.Busy(prepareBusy.Detail);
                case SqliteStorageFailure prepareFailure:
                    return new StorageFailure(prepareFailure.Detail);
                case not null:
                    return new StorageFailure("Unexpected prepare outcome during storage migration vacuum.");
            }

            var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (!exclusive.Acquired)
            {
                return StorageFailure.Busy($"Database '{databaseKey}' has {exclusive.ActiveReaders} active reader(s); storage migration vacuum deferred.");
            }

            try
            {
                LeaveHotForCut(databaseKey, targetPath);
                var restored = await SqliteAdapter.CommitPreparedSourceAsync(
                    stagedPath,
                    targetPath,
                    cancellationToken).ConfigureAwait(false);
                switch (restored)
                {
                    case SqliteRestoreCompleted:
                        var bytesAfter = FileLength(targetPath) + FileLength($"{targetPath}-wal");
                        return new StorageMigrationReport(
                            databaseKey,
                            false,
                            rowsCompressed,
                            opLogCompressed,
                            queueCompressed,
                            ftsConverted,
                            true,
                            bytesBefore,
                            bytesAfter);
                    case SqliteBusy restoreBusy:
                        return StorageFailure.Busy(restoreBusy.Detail);
                    case SqliteStorageFailure restoreFailure:
                        return new StorageFailure(restoreFailure.Detail);
                    default:
                        return new StorageFailure("Unexpected restore outcome during storage migration vacuum.");
                }
            }
            finally
            {
                EndExclusive(exclusive);
            }
        }
        finally
        {
            SqliteAdapter.DeleteWithSidecars(stagedPath);
        }
    }

    private async ValueTask<StorageFailure?> BuildVacuumedStageAsync(
        string targetPath,
        string stagedPath,
        CancellationToken cancellationToken)
    {
        var opened = await SqliteAdapter.OpenDirectAsync(targetPath, cancellationToken).ConfigureAwait(false);
        if (opened is SqliteBusy busy)
        {
            return StorageFailure.Busy(busy.Detail);
        }

        if (opened is SqliteStorageFailure openFailure)
        {
            return new StorageFailure(openFailure.Detail);
        }

        if (opened is not SqliteConnection sourceConn)
        {
            return new StorageFailure("Unexpected database open result during storage migration vacuum.");
        }

        await using (sourceConn.ConfigureAwait(false))
        {
            if (sourceConn.State != ConnectionState.Open
                || sourceConn.Handle is not { IsInvalid: false, IsClosed: false } sourceDb
                || raw.sqlite3_get_autocommit(sourceDb) == 0)
            {
                return new StorageFailure("Database handle was not ready for storage migration vacuum.");
            }

            SqliteAdapter.SkipCheckpointOnClose(sourceDb);
            SqliteAdapter.ForgetHandleConfiguration(sourceConn);
            _ = raw.sqlite3_busy_timeout(sourceDb, StorageMigrationBusyTimeoutMs);
            _ = raw.sqlite3_exec(sourceDb, DisableMmapPragma);
            _ = raw.sqlite3_exec(sourceDb, StorageMigrationTempStoreFilePragma);
            PayloadCodec.LoadDictionariesRaw(sourceDb);

            var pragmaRc = raw.sqlite3_exec(sourceDb, SqliteAdapter.NewDatabasePragma) & 0xFF;
            if (pragmaRc != raw.SQLITE_OK)
            {
                return new StorageFailure($"Failed to configure incremental auto_vacuum before vacuum: {raw.sqlite3_errmsg(sourceDb).utf8_to_string()}");
            }

            try
            {
                await using var pacer = DurableFiles.StartWritebackPacer(stagedPath, timeProvider, cancellationToken);
                await using var vacuumCmd = sourceConn.CreateCommand();
                vacuumCmd.CommandText = StorageMigrationVacuumIntoSql;
                vacuumCmd.CommandTimeout = 0;
                vacuumCmd.Parameters.AddWithValue("@target", stagedPath);
                using (cancellationToken.Register(static state => raw.sqlite3_interrupt((sqlite3)state!), sourceDb))
                {
                    await vacuumCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                return null;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
            {
                return StorageFailure.Busy(ex.Message);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                return new StorageFailure(ex.Message);
            }
        }
    }

    private static async ValueTask<SqliteStorageFailure?> PrepareVacuumedTargetAsync(
        SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        var autoVacuum = await SqliteAdapter.ScalarAsync(conn, null, "PRAGMA auto_vacuum;", [], cancellationToken).ConfigureAwait(false);
        if (autoVacuum is not SqliteScalarValue { Value: long mode } || mode != 2)
        {
            return new SqliteStorageFailure("Compacted database did not enable incremental auto_vacuum.");
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, null, StorageMigrationMetaTableSql, [], cancellationToken).ConfigureAwait(false)) is { } tableFailure)
        {
            return new SqliteStorageFailure(tableFailure.Detail);
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                null,
                StorageMigrationMetaWriteSql,
                [("@key", StorageFormatVersionMetaKey), ("@value", CurrentStorageFormatVersion.ToString(CultureInfo.InvariantCulture))],
                cancellationToken).ConfigureAwait(false)) is { } stampFailure)
        {
            return new SqliteStorageFailure(stampFailure.Detail);
        }

        return null;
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

    private static long ComputeStorageLiveBytes(long pageCount, long freelistCount, long pageSize)
    {
        if (pageSize <= 0)
        {
            return 0;
        }

        var livePages = Math.Max(0L, pageCount - freelistCount);
        return livePages <= long.MaxValue / pageSize ? livePages * pageSize : long.MaxValue;
    }

    private static bool HasEnoughFreeSpaceForVacuumInto(string dbPath, long liveBytes)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            var requiredBytes = checked(liveBytes + liveBytes / 4 + StorageMigrationVacuumHeadroomBytes);
            return new DriveInfo(directory).AvailableFreeSpace > requiredBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            return false;
        }
    }
}
