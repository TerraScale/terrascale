using Microsoft.Data.Sqlite;

namespace TerraScale.Engine.Storage;

internal static partial class SqliteAdapter
{
    internal static SqliteWriteOutcome MapWriteError(SqliteException ex)
    {
        var detail = NormalizeSqliteMessage(ex.Message);
        if (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode) { return new SqliteBusy(detail); }
        if (ex.SqliteErrorCode == SqliteInterruptCode) { return new SqliteStorageFailure(InterruptedMessage); }
        if (ex.SqliteExtendedErrorCode is SqliteConstraintUnique or SqliteConstraintPrimaryKey) { return new SqliteUniqueViolation(detail); }
        if (ex.SqliteExtendedErrorCode == SqliteConstraintForeignKey) { return new SqliteForeignKeyViolation(detail); }
        if (ex.SqliteErrorCode == SqliteConstraintCode)
        {
            if (detail.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)) { return new SqliteUniqueViolation(detail); }
            if (detail.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase)) { return new SqliteForeignKeyViolation(detail); }
            return new SqliteConstraintViolation(detail);
        }
        return new SqliteStorageFailure(detail);
    }

    private static string NormalizeSqliteMessage(string message)
    {
        const string prefix = "SQLite Error ";
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
        {
            return message;
        }

        var quoteStart = message.IndexOf(": '", prefix.Length, StringComparison.Ordinal);
        if (quoteStart < 0 || !message.EndsWith("'.", StringComparison.Ordinal))
        {
            return message;
        }

        var innerStart = quoteStart + 3;
        var innerLength = message.Length - innerStart - 2;
        return innerLength > 0 ? message.Substring(innerStart, innerLength) : message;
    }

    private static SqliteReturningOutcome<T> MapReturningError<T>(SqliteException ex)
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
