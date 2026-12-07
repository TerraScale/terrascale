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
}
