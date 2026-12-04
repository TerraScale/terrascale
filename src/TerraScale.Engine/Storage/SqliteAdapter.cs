using Microsoft.Data.Sqlite;

namespace TerraScale.Engine.Storage;

public readonly record struct SqliteUniqueViolation(string Detail);

public readonly record struct SqliteForeignKeyViolation(string Detail);

public readonly record struct SqliteConstraintViolation(string Detail);

public readonly record struct SqliteBusy(string Detail);

public readonly record struct SqliteStorageFailure(string Detail);

public readonly record struct SqliteScalarValue(object? Value);

public readonly union SqliteWriteOutcome(
    int,
    SqliteUniqueViolation,
    SqliteForeignKeyViolation,
    SqliteConstraintViolation,
    SqliteBusy,
    SqliteStorageFailure);

public readonly union SqliteScalarOutcome(
    SqliteScalarValue,
    SqliteUniqueViolation,
    SqliteForeignKeyViolation,
    SqliteConstraintViolation,
    SqliteBusy,
    SqliteStorageFailure);

public readonly union SqliteQueryOutcome<T>(
    IReadOnlyList<T>,
    SqliteBusy,
    SqliteStorageFailure);

public readonly union SqliteOpenOutcome(
    SqliteConnection,
    SqliteBusy,
    SqliteStorageFailure);

internal static class SqliteAdapter
{
    private const int SqliteBusyCode = 5;
    private const int SqliteLockedCode = 6;
    private const int SqliteConstraintCode = 19;
    private const int SqliteConstraintUnique = 2067;
    private const int SqliteConstraintPrimaryKey = 1555;
    private const int SqliteConstraintForeignKey = 787;

    public static async ValueTask<SqliteOpenOutcome> OpenAsync(string path, CancellationToken cancellationToken)
    {
        SqliteConnection? connection = null;
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared,
                ForeignKeys = true,
            };
            connection = new SqliteConnection(builder.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var opened = connection;
            connection = null;
            return opened;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            return new SqliteBusy(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            return new SqliteStorageFailure(ex.Message);
        }
    }

    public static async ValueTask<SqliteWriteOutcome> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            using var command = BuildCommand(connection, transaction, sql, parameters);
            var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return affected;
        }
        catch (SqliteException ex)
        {
            return MapWriteError(ex);
        }
    }

    public static async ValueTask<SqliteScalarOutcome> ScalarAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            using var command = BuildCommand(connection, transaction, sql, parameters);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return new SqliteScalarValue(value == DBNull.Value ? null : value);
        }
        catch (SqliteException ex)
        {
            return MapScalarError(ex);
        }
    }

    public static async ValueTask<SqliteQueryOutcome<T>> QueryAsync<T>(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<SqliteDataReader, T> map,
        CancellationToken cancellationToken)
    {
        try
        {
            using var command = BuildCommand(connection, transaction, sql, parameters);
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var list = new List<T>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                list.Add(map(reader));
            }
            return list;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        catch (SqliteException ex)
        {
            return new SqliteStorageFailure(ex.Message);
        }
    }

    public static async ValueTask<SqliteWriteOutcome> CommitAsync(
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (SqliteException ex)
        {
            return MapWriteError(ex);
        }
    }

    public static async ValueTask RollbackQuietlyAsync(SqliteTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync().ConfigureAwait(false);
        }
        catch (SqliteException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static SqliteCommand BuildCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < parameters.Count; i++)
        {
            var (name, value) = parameters[i];
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }

    private static SqliteWriteOutcome MapWriteError(SqliteException ex)
    {
        if (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        if (ex.SqliteExtendedErrorCode is SqliteConstraintUnique or SqliteConstraintPrimaryKey)
        {
            return new SqliteUniqueViolation(ex.Message);
        }
        if (ex.SqliteExtendedErrorCode == SqliteConstraintForeignKey)
        {
            return new SqliteForeignKeyViolation(ex.Message);
        }
        if (ex.SqliteErrorCode == SqliteConstraintCode)
        {
            if (ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                return new SqliteUniqueViolation(ex.Message);
            }
            if (ex.Message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
            {
                return new SqliteForeignKeyViolation(ex.Message);
            }
            return new SqliteConstraintViolation(ex.Message);
        }
        return new SqliteStorageFailure(ex.Message);
    }

    private static SqliteScalarOutcome MapScalarError(SqliteException ex)
    {
        var mapped = MapWriteError(ex);
        return mapped switch
        {
            int => new SqliteStorageFailure(ex.Message),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }
}
