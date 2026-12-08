using Microsoft.Data.Sqlite;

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

    public static async ValueTask<SqliteCheckpointOutcome> CheckpointAsync(SqliteConnection connection, bool truncate, CancellationToken cancellationToken)
    {
        try
        {
            if (truncate)
            {
                ForgetHandleConfiguration(connection);
                using var timeout = connection.CreateCommand();
                timeout.CommandText = TruncateBusyTimeoutPragma;
                await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using var command = connection.CreateCommand();
            command.CommandText = truncate ? "PRAGMA wal_checkpoint(TRUNCATE);" : "PRAGMA wal_checkpoint(PASSIVE);";
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new SqliteCheckpointed(true);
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
    }

    public static async ValueTask<SqliteRestoreOutcome> RestoreFromFileAsync(
        string sourceSnapshotPath,
        string targetDbPath,
        CancellationToken cancellationToken,
        Func<SqliteConnection, CancellationToken, ValueTask<SqliteStorageFailure?>>? prepareTarget = null)
    {
        if (ValidateSnapshotFile(sourceSnapshotPath) is { } invalid)
        {
            return invalid;
        }

        SweepRestoreTempFiles(targetDbPath);
        var tempPath = $"{targetDbPath}.restore-{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var source = new SqliteConnection(BuildDirectConnectionString(sourceSnapshotPath, SqliteOpenMode.ReadOnly)))
            {
                await using var target = new SqliteConnection(BuildDirectConnectionString(tempPath, SqliteOpenMode.ReadWriteCreate));
                await source.OpenAsync(cancellationToken).ConfigureAwait(false);
                await target.OpenAsync(cancellationToken).ConfigureAwait(false);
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
                if (prepareTarget is not null && await prepareTarget(target, cancellationToken).ConfigureAwait(false) is { } prepareFailure)
                {
                    return prepareFailure;
                }

                using var pragma = target.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode = DELETE;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            FlushToDisk(tempPath);
            ClearPool(targetDbPath);
            if (await DrainTargetWalAsync(targetDbPath, cancellationToken).ConfigureAwait(false) is { } drainFailure)
            {
                return drainFailure;
            }

            DeleteSidecars(targetDbPath);
            File.Move(tempPath, targetDbPath, overwrite: true);
            DeleteSidecars(targetDbPath);
            ClearPool(targetDbPath);
            return new SqliteRestoreCompleted(targetDbPath);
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

    private static void SweepRestoreTempFiles(string targetDbPath)
    {
        var directory = Path.GetDirectoryName(targetDbPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        var prefix = $"{Path.GetFileName(targetDbPath)}.restore-";
        try
        {
            foreach (var leftover in Directory.EnumerateFiles(directory, $"{prefix}*.tmp*"))
            {
                DeleteQuietly(leftover);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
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
