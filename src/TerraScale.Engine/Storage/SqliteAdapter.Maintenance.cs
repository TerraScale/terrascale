using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Storage;

namespace TerraScale.Engine.Storage;

public readonly record struct SqliteIntegrityOk;

public readonly record struct SqliteIntegrityCorrupt(string Detail);

public readonly union SqliteIntegrityOutcome(
    SqliteIntegrityOk,
    SqliteIntegrityCorrupt,
    SqliteBusy,
    SqliteStorageFailure);

public readonly record struct SqliteCheckpointed(bool Complete);

public readonly union SqliteCheckpointOutcome(
    SqliteCheckpointed,
    SqliteBusy,
    SqliteStorageFailure);

internal static partial class SqliteAdapter
{
    private const int SqliteCorruptCode = 11;
    private const int SqliteNotADatabaseCode = 26;
    private const string IntegrityOkResult = "ok";
    private const string TruncateBusyTimeoutPragma = "PRAGMA busy_timeout = 1000;";
    private const string BoundedTruncateBusyTimeoutPragma = "PRAGMA busy_timeout = 50;";
    private const string RestoreDefaultBusyTimeoutPragma = "PRAGMA busy_timeout = 5000;";

    public static async ValueTask<SqliteIntegrityOutcome> QuickCheckAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqliteConnection(BuildDirectConnectionString(path, SqliteOpenMode.ReadWrite));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check(1);";
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is string text && string.Equals(text, IntegrityOkResult, StringComparison.Ordinal)
                ? new SqliteIntegrityOk()
                : new SqliteIntegrityCorrupt(result as string ?? "quick_check returned no result.");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorruptCode or SqliteNotADatabaseCode)
        {
            return new SqliteIntegrityCorrupt(ex.Message);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
    }

    public static ValueTask<SqliteCheckpointOutcome> CheckpointAsync(SqliteConnection connection, bool truncate, CancellationToken cancellationToken) =>
        CheckpointCoreAsync(connection, truncate, TruncateBusyTimeoutPragma, restoreDefaultBusyTimeout: false, cancellationToken);

    public static ValueTask<SqliteCheckpointOutcome> CheckpointBoundedTruncateAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        CheckpointCoreAsync(connection, truncate: true, BoundedTruncateBusyTimeoutPragma, restoreDefaultBusyTimeout: true, cancellationToken);

    private static ValueTask<SqliteCheckpointOutcome> CheckpointCoreAsync(
        SqliteConnection connection, bool truncate, string busyTimeoutPragma, CancellationToken cancellationToken) =>
        CheckpointCoreAsync(connection, truncate, busyTimeoutPragma, restoreDefaultBusyTimeout: false, cancellationToken);

    private static async ValueTask<SqliteCheckpointOutcome> CheckpointCoreAsync(
        SqliteConnection connection, bool truncate, string busyTimeoutPragma, bool restoreDefaultBusyTimeout, CancellationToken cancellationToken)
    {
        var timeoutModified = false;
        try
        {
            if (truncate)
            {
                ForgetHandleConfiguration(connection);
                using var timeout = connection.CreateCommand();
                timeout.CommandText = busyTimeoutPragma;
                await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                timeoutModified = true;
            }

            using var command = connection.CreateCommand();
            command.CommandText = truncate ? "PRAGMA wal_checkpoint(TRUNCATE);" : "PRAGMA wal_checkpoint(PASSIVE);";
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new SqliteStorageFailure("SQLite returned no WAL checkpoint status.");
            }

            var busy = reader.GetInt64(0);
            var log = reader.GetInt64(1);
            var moved = reader.GetInt64(2);
            return new SqliteCheckpointed(busy == 0 && (log < 0 || moved >= log));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
        finally
        {
            if (timeoutModified && restoreDefaultBusyTimeout && connection.State == System.Data.ConnectionState.Open)
            {
                try
                {
                    using var restore = connection.CreateCommand();
                    restore.CommandText = RestoreDefaultBusyTimeoutPragma;
                    await restore.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    public static bool TryRestartLog(SqliteConnection connection)
    {
        if (!TryBeginImmediate(connection, out var transaction, out _))
        {
            return false;
        }

        using (transaction)
        {
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "PRAGMA user_version;";
                var version = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                command.CommandText = $"PRAGMA user_version = {version.ToString(CultureInfo.InvariantCulture)};";
                command.ExecuteNonQuery();
                transaction.Commit();
                return true;
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                return false;
            }
        }
    }

    public static async ValueTask<SqliteRestoreOutcome> RestoreFromFileAsync(
        string sourceSnapshotPath,
        string targetDbPath,
        CancellationToken cancellationToken,
        Func<SqliteConnection, CancellationToken, ValueTask<SqliteStorageFailure?>>? prepareTarget = null,
        bool consumeSource = false)
    {
        if (ValidateSnapshotFile(sourceSnapshotPath) is { } invalid)
        {
            return invalid;
        }

        if (consumeSource && CanConsumeSourceInPlace(sourceSnapshotPath, targetDbPath))
        {
            return await RestoreByConsumingSourceAsync(sourceSnapshotPath, targetDbPath, prepareTarget, cancellationToken).ConfigureAwait(false);
        }

        var tempPath = $"{targetDbPath}.restore-{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var source = new SqliteConnection(BuildDirectConnectionString(sourceSnapshotPath, SqliteOpenMode.ReadOnly)))
            {
                await using var target = new SqliteConnection(BuildDirectConnectionString(tempPath, SqliteOpenMode.ReadWriteCreate));
                await source.OpenAsync(cancellationToken).ConfigureAwait(false);
                await target.OpenAsync(cancellationToken).ConfigureAwait(false);
                using (var prepPragma = target.CreateCommand())
                {
                    prepPragma.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
                    await prepPragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                using (var check = source.CreateCommand())
                {
                    check.CommandText = "PRAGMA quick_check;";
                    if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string verdict
                        || !string.Equals(verdict, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        return new SqliteStorageFailure("Snapshot failed SQLite integrity check.");
                    }
                }

                source.BackupDatabase(target);
                if (prepareTarget is not null)
                {
                    using (var afterBackupPragma = target.CreateCommand())
                    {
                        afterBackupPragma.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
                        await afterBackupPragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    if (await prepareTarget(target, cancellationToken).ConfigureAwait(false) is { } prepareFailure)
                    {
                        return prepareFailure;
                    }
                }

                using var pragma = target.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode = DELETE;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return await CommitRestoredFileAsync(tempPath, targetDbPath, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
        finally
        {
            DeleteQuietly(tempPath);
            DeleteQuietly($"{tempPath}-journal");
            DeleteSidecars(tempPath);
        }
    }

    private static async ValueTask<SqliteRestoreOutcome> RestoreByConsumingSourceAsync(
        string sourceSnapshotPath,
        string targetDbPath,
        Func<SqliteConnection, CancellationToken, ValueTask<SqliteStorageFailure?>>? prepareTarget,
        CancellationToken cancellationToken)
    {
        try
        {
            await using (var target = new SqliteConnection(BuildDirectConnectionString(sourceSnapshotPath, SqliteOpenMode.ReadWrite)))
            {
                await target.OpenAsync(cancellationToken).ConfigureAwait(false);
                using (var prepPragma = target.CreateCommand())
                {
                    prepPragma.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
                    await prepPragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                using (var check = target.CreateCommand())
                {
                    check.CommandText = "PRAGMA quick_check;";
                    if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string verdict
                        || !string.Equals(verdict, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        return new SqliteStorageFailure("Snapshot failed SQLite integrity check.");
                    }
                }

                if (prepareTarget is not null && await prepareTarget(target, cancellationToken).ConfigureAwait(false) is { } prepareFailure)
                {
                    return prepareFailure;
                }

                using var pragma = target.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode = DELETE;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return await CommitRestoredFileAsync(sourceSnapshotPath, targetDbPath, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
        finally
        {
            DeleteQuietly($"{sourceSnapshotPath}-journal");
            DeleteSidecars(sourceSnapshotPath);
        }
    }

    private static async ValueTask<SqliteRestoreOutcome> CommitRestoredFileAsync(
        string stagedPath,
        string targetDbPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FlushToDisk(stagedPath);
        ClearPool(targetDbPath);
        if (await DrainTargetWalAsync(targetDbPath, cancellationToken).ConfigureAwait(false) is { } drainFailure)
        {
            return drainFailure;
        }

        cancellationToken.ThrowIfCancellationRequested();
        DeleteSidecars(targetDbPath);
        File.Move(stagedPath, targetDbPath, overwrite: true);
        if (Path.GetDirectoryName(Path.GetFullPath(targetDbPath)) is { Length: > 0 } parentDir)
        {
            DurableFiles.SyncDirectory(parentDir);
        }

        DeleteSidecars(targetDbPath);
        ClearPool(targetDbPath);
        return new SqliteRestoreCompleted(targetDbPath);
    }

    private static bool CanConsumeSourceInPlace(string sourcePath, string targetPath)
    {
        var fullSource = Path.GetFullPath(sourcePath);
        var fullTarget = Path.GetFullPath(targetPath);
        if (string.Equals(fullSource, fullTarget, StringComparison.Ordinal))
        {
            return false;
        }

        var sourceDir = Path.GetDirectoryName(fullSource);
        var targetDir = Path.GetDirectoryName(fullTarget);
        return !string.IsNullOrEmpty(sourceDir) && string.Equals(sourceDir, targetDir, StringComparison.Ordinal);
    }

    private static SqliteStorageFailure? ValidateSnapshotFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { return new SqliteStorageFailure($"Snapshot file '{path}' does not exist."); }
            if (info.Length < SqliteHeaderMagic.Length) { return new SqliteStorageFailure("Snapshot file is empty or truncated."); }
            Span<byte> header = stackalloc byte[16];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { stream.ReadExactly(header); }
            return header.SequenceEqual(SqliteHeaderMagic) ? null : new SqliteStorageFailure("Snapshot file is not a SQLite database.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
    }
}
