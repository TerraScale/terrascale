using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;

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

public readonly union SqliteReturningOutcome<T>(
    IReadOnlyList<T>,
    SqliteUniqueViolation,
    SqliteForeignKeyViolation,
    SqliteConstraintViolation,
    SqliteBusy,
    SqliteStorageFailure);

public readonly union SqliteOpenOutcome(
    SqliteConnection,
    SqliteBusy,
    SqliteStorageFailure);

public readonly record struct SqliteBackupCompleted(string FilePath, long SizeBytes);

public readonly union SqliteBackupOutcome(
    SqliteBackupCompleted,
    SqliteBusy,
    SqliteStorageFailure);

public readonly record struct SqliteRestoreCompleted(string TargetPath);

public readonly union SqliteRestoreOutcome(
    SqliteRestoreCompleted,
    SqliteBusy,
    SqliteStorageFailure);

internal static partial class SqliteAdapter
{
    private const int SqliteBusyCode = 5;
    private const int SqliteLockedCode = 6;
    private const int SqliteConstraintCode = 19;
    private const int SqliteConstraintUnique = 2067;
    private const int SqliteConstraintPrimaryKey = 1555;
    private const int SqliteConstraintForeignKey = 787;
    private const int SqliteInterruptCode = 9;

    public const int DefaultCacheSizeKb = 512;

    public const int CommandTimeoutSeconds = 5;

    private const string InterruptedMessage = "The SQLite statement was interrupted before it finished.";

    private const int MaxCachedCommands = 64;

    private static readonly ConditionalWeakTable<sqlite3, ConfiguredHandle> ConfiguredHandles = new();

    private static readonly ConditionalWeakTable<SqliteConnection, CommandCache> CommandCaches = new();

    public static readonly TimeSpan ReadCommandTimeout = TimeSpan.FromSeconds(CommandTimeoutSeconds);

    private static int _cacheSizeKb = DefaultCacheSizeKb;

    public const string NewDatabasePragma = "PRAGMA auto_vacuum = INCREMENTAL;";

    public const string WalPragma = "PRAGMA journal_mode = WAL;";

    private static ReadOnlySpan<byte> SqliteHeaderMagic => "SQLite format 3\0"u8;

    public static int CacheSizeKb => Volatile.Read(ref _cacheSizeKb);

    private static string ConnectionPragmas(int cacheSizeKb) =>
        $"PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -{cacheSizeKb.ToString(CultureInfo.InvariantCulture)}; PRAGMA wal_autocheckpoint = 1000; PRAGMA journal_size_limit = 67108864;";

    public static void ConfigureCacheSizeKb(int kilobytes)
    {
        if (kilobytes > 0)
        {
            Volatile.Write(ref _cacheSizeKb, kilobytes);
        }
    }

    public static ValueTask<SqliteOpenOutcome> OpenAsync(string path, CancellationToken cancellationToken) =>
        OpenWithAsync(PooledConnectionString(path), cancellationToken);

    public static ValueTask<SqliteOpenOutcome> OpenDirectAsync(string path, CancellationToken cancellationToken) =>
        OpenWithAsync(BuildDirectConnectionString(path, SqliteOpenMode.ReadWrite), cancellationToken);

    private static async ValueTask<SqliteOpenOutcome> OpenWithAsync(string connectionString, CancellationToken cancellationToken)
    {
        SqliteConnection? connection = null;
        try
        {
            connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ConfigureHandleAsync(connection, cancellationToken).ConfigureAwait(false);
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

    private static async ValueTask ConfigureHandleAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var cacheSizeKb = CacheSizeKb;
        var handle = connection.Handle;
        if (handle is not null && ConfiguredHandles.TryGetValue(handle, out var configured) && configured.CacheSizeKb == cacheSizeKb)
        {
            return;
        }

        using var pragma = connection.CreateCommand();
        pragma.CommandText = ConnectionPragmas(cacheSizeKb);
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (handle is not null)
        {
            ConfiguredHandles.AddOrUpdate(handle, new ConfiguredHandle(cacheSizeKb));
        }
    }

    internal static void ForgetHandleConfiguration(SqliteConnection connection)
    {
        if (connection.Handle is { } handle)
        {
            ConfiguredHandles.Remove(handle);
        }
    }

    public static void ClearPool(string path)
    {
        using var connection = new SqliteConnection(PooledConnectionString(path));
        SqliteConnection.ClearPool(connection);
    }

    private static string PooledConnectionString(string path) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
        }.ToString();

    public static bool TryBeginImmediate(
        SqliteConnection connection,
        [NotNullWhen(true)] out SqliteTransaction? transaction,
        out StorageFailure failure)
    {
        var previousTimeout = connection.DefaultTimeout;
        connection.DefaultTimeout = CommandTimeoutSeconds;
        try
        {
            transaction = connection.BeginTransaction();
            failure = default;
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            transaction = null;
            failure = StorageFailure.Busy(ex.Message);
            return false;
        }
        catch (SqliteException ex)
        {
            transaction = null;
            failure = new StorageFailure(ex.Message);
            return false;
        }
        finally
        {
            connection.DefaultTimeout = previousTimeout;
        }
    }

    public static async ValueTask<SqliteWriteOutcome> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            var affected = await rented.Command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return affected;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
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
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            var value = await rented.Command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return new SqliteScalarValue(value == DBNull.Value ? null : value);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (SqliteException ex)
        {
            return MapScalarError(ex);
        }
    }

    public static ValueTask<SqliteQueryOutcome<T>> QueryAsync<T>(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<SqliteDataReader, T> map,
        CancellationToken cancellationToken) =>
        QueryAsync(connection, transaction, sql, parameters, map, keepReading: null, cancellationToken);

    public static async ValueTask<SqliteQueryOutcome<T>> QueryAsync<T>(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<SqliteDataReader, T> map,
        Func<T, bool>? keepReading,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            using var reader = await rented.Command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var list = new List<T>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = map(reader);
                list.Add(item);
                if (keepReading is not null && !keepReading(item))
                {
                    break;
                }
            }
            return list;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode)
        {
            return new SqliteStorageFailure(InterruptedMessage);
        }
        catch (SqliteException ex)
        {
            return new SqliteStorageFailure(ex.Message);
        }
    }

    public static async ValueTask<SqliteReturningOutcome<T>> ReturningAsync<T>(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<SqliteDataReader, T> map,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            using var reader = await rented.Command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var list = new List<T>(1);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                list.Add(map(reader));
            }
            return list;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (SqliteException ex)
        {
            return MapReturningError<T>(ex);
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

    public static async ValueTask<SqliteBackupOutcome> BackupToFileAsync(
        SqliteConnection source,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Path.GetDirectoryName(fullPath) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            await using (var destination = new SqliteConnection(BuildDirectConnectionString(tempPath, SqliteOpenMode.ReadWriteCreate)))
            {
                await destination.OpenAsync(cancellationToken).ConfigureAwait(false);
                source.BackupDatabase(destination);
                using var pragma = destination.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode = DELETE;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            FlushToDisk(tempPath);
            File.Move(tempPath, fullPath, overwrite: true);
            return new SqliteBackupCompleted(fullPath, new FileInfo(fullPath).Length);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            DeleteQuietly(tempPath);
            return new SqliteBusy(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(tempPath);
            return new SqliteStorageFailure(ex.Message);
        }
    }

    public static async ValueTask<SqliteRestoreOutcome> RestoreFromFileAsync(
        string sourceSnapshotPath,
        string targetDbPath,
        CancellationToken cancellationToken)
    {
        if (ValidateSnapshotFile(sourceSnapshotPath) is { } invalid)
        {
            return invalid;
        }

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
        }
    }

    private static SqliteStorageFailure? ValidateSnapshotFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return new SqliteStorageFailure($"Snapshot file '{path}' does not exist.");
            }

            if (info.Length < SqliteHeaderMagic.Length)
            {
                return new SqliteStorageFailure("Snapshot file is empty or truncated.");
            }

            Span<byte> header = stackalloc byte[16];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                stream.ReadExactly(header);
            }

            return header.SequenceEqual(SqliteHeaderMagic)
                ? null
                : new SqliteStorageFailure("Snapshot file is not a SQLite database.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
    }

    private static string BuildDirectConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
        }.ToString();

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteSidecars(string dbPath)
    {
        DeleteQuietly($"{dbPath}-wal");
        DeleteQuietly($"{dbPath}-shm");
    }

    private static RentedCommand RentCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters)
    {
        var cache = CommandCaches.GetValue(connection, static _ => new CommandCache());
        var command = cache.Find(connection.Handle, sql);
        var owned = false;
        if (command is null)
        {
            command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = CommandTimeoutSeconds;
            owned = !cache.TryAdd(sql, command);
        }

        command.Transaction = transaction;
        command.Parameters.Clear();
        for (var i = 0; i < parameters.Count; i++)
        {
            var (name, value) = parameters[i];
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return new RentedCommand(command, owned);
    }

    private readonly struct RentedCommand(SqliteCommand command, bool owned) : IDisposable
    {
        public SqliteCommand Command { get; } = command;

        public void Dispose()
        {
            if (owned)
            {
                Command.Dispose();
            }
        }
    }

    private sealed class CommandCache
    {
        private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);
        private sqlite3? _handle;

        public SqliteCommand? Find(sqlite3? handle, string sql)
        {
            if (!ReferenceEquals(_handle, handle))
            {
                _commands.Clear();
                _handle = handle;
                return null;
            }

            return _commands.GetValueOrDefault(sql);
        }

        public bool TryAdd(string sql, SqliteCommand command) =>
            _commands.Count < MaxCachedCommands && _commands.TryAdd(sql, command);
    }

    private sealed record ConfiguredHandle(int CacheSizeKb);

    private static SqliteWriteOutcome MapWriteError(SqliteException ex)
    {
        if (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        if (ex.SqliteErrorCode == SqliteInterruptCode)
        {
            return new SqliteStorageFailure(InterruptedMessage);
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
