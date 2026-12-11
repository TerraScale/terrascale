using System.Collections.Concurrent;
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

    public const int DefaultCacheSizeKb = 8192;

    public const int CommandTimeoutSeconds = 5;

    private const string InterruptedMessage = "The SQLite statement was interrupted before it finished.";

    private const int MaxCachedCommands = 64;

    public const long DefaultMmapSizeBytes = 67108864;

    public const int DefaultWalAutoCheckpoint = 4000;

    public static readonly TimeSpan ReadCommandTimeout = TimeSpan.FromSeconds(CommandTimeoutSeconds);

    private static int _cacheSizeKb = DefaultCacheSizeKb;

    private static string _cachedPragmas = BuildConnectionPragmas(DefaultCacheSizeKb);

    private static readonly ConditionalWeakTable<sqlite3, RawHandleState> ConfiguredHandles = new();

    private static readonly ConditionalWeakTable<SqliteConnection, CommandCache> CommandCaches = new();

    private static readonly ConcurrentDictionary<string, HandleBucket> PooledHandleBuckets = new(StringComparer.Ordinal);

    public const string NewDatabasePragma = "PRAGMA auto_vacuum = NONE;";

    public const string WalPragma = "PRAGMA journal_mode = WAL;";

    private static ReadOnlySpan<byte> SqliteHeaderMagic => "SQLite format 3\0"u8;

    public static int CacheSizeKb => Volatile.Read(ref _cacheSizeKb);

    public static string ConnectionPragmas => Volatile.Read(ref _cachedPragmas);

    private static string BuildConnectionPragmas(int cacheSizeKb) =>
        $"PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -{cacheSizeKb.ToString(CultureInfo.InvariantCulture)}; PRAGMA mmap_size = {DefaultMmapSizeBytes.ToString(CultureInfo.InvariantCulture)}; PRAGMA wal_autocheckpoint = {DefaultWalAutoCheckpoint.ToString(CultureInfo.InvariantCulture)}; PRAGMA journal_size_limit = 67108864;";

    public static void ConfigureCacheSizeKb(int kilobytes)
    {
        if (kilobytes > 0)
        {
            Volatile.Write(ref _cacheSizeKb, kilobytes);
            Volatile.Write(ref _cachedPragmas, BuildConnectionPragmas(kilobytes));
        }
    }

    public static RawHandleState? GetPooledHandleState(sqlite3 handle) =>
        ConfiguredHandles.TryGetValue(handle, out var state) && state.IsPooled ? state : null;

    internal static bool IsHandleCurrent(SqliteConnection connection) =>
        connection.Handle is { } handle
        && ConfiguredHandles.TryGetValue(handle, out var state)
        && state.CacheSizeKb == Volatile.Read(ref _cacheSizeKb);

    public static ValueTask<SqliteOpenOutcome> OpenAsync(string path, CancellationToken cancellationToken) =>
        OpenWith(BuildPooledConnectionString(path), path, cancellationToken);

    public static ValueTask<SqliteOpenOutcome> OpenPooledAsync(string connectionString, CancellationToken cancellationToken) =>
        OpenWith(connectionString, poolPath: null, cancellationToken);

    public static ValueTask<SqliteOpenOutcome> OpenPooledAsync(string connectionString, string poolPath, CancellationToken cancellationToken) =>
        OpenWith(connectionString, poolPath, cancellationToken);

    public static ValueTask<SqliteOpenOutcome> OpenDirectAsync(string path, CancellationToken cancellationToken) =>
        OpenWith(BuildDirectConnectionString(path, SqliteOpenMode.ReadWrite), poolPath: null, cancellationToken);

    internal static bool TryOpenPooledLive(
        string connectionString,
        string poolPath,
        [NotNullWhen(true)] out LiveConnectionEntry? entry)
    {
        SqliteConnection? connection = null;
        try
        {
            connection = new SqliteConnection(connectionString);
            connection.Open();
            var handle = connection.Handle;
            if (handle is null)
            {
                connection.Dispose();
                entry = null;
                return false;
            }

            var cacheKb = Volatile.Read(ref _cacheSizeKb);
            if (!ConfiguredHandles.TryGetValue(handle, out var state) || state.CacheSizeKb != cacheKb)
            {
                using var pragma = connection.CreateCommand();
                pragma.CommandText = Volatile.Read(ref _cachedPragmas);
                pragma.ExecuteNonQuery();
                if (state is not null)
                {
                    state.CacheSizeKb = cacheKb;
                }
                else
                {
                    state = new RawHandleState(cacheKb, isPooled: true);
                    ConfiguredHandles.AddOrUpdate(handle, state);
                    RegisterPooledHandle(poolPath, state);
                }
            }

            var opened = connection;
            connection = null;
            entry = new LiveConnectionEntry(opened, handle, state);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            connection?.Dispose();
            entry = null;
            return false;
        }
    }

    internal static bool TryOpenHotRawLive(
        string path,
        int schemaVersion,
        [NotNullWhen(true)] out RawHotEntry? entry)
    {
        var rc = raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_NOMUTEX, null);
        if (rc != raw.SQLITE_OK || db is null || db.IsInvalid)
        {
            db?.Dispose();
            entry = null;
            return false;
        }

        var pragmas = ConnectionPragmas;
        var cacheSizeKb = CacheSizeKb;
        if (raw.sqlite3_exec(db, pragmas) != raw.SQLITE_OK)
        {
            db.Dispose();
            entry = null;
            return false;
        }

        var state = new RawHandleState(cacheSizeKb, isPooled: true, isExclusiveHot: true);
        entry = new RawHotEntry(db, state, schemaVersion);
        return true;
    }

    private static ValueTask<SqliteOpenOutcome> OpenWith(string connectionString, string? poolPath, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SqliteOpenOutcome>(cancellationToken);
        }

        SqliteConnection? connection = null;
        try
        {
            connection = new SqliteConnection(connectionString);
            connection.Open();
            var cacheKb = Volatile.Read(ref _cacheSizeKb);
            var handle = connection.Handle;
            if (handle is null || !ConfiguredHandles.TryGetValue(handle, out var configured) || configured.CacheSizeKb != cacheKb)
            {
                using var pragma = connection.CreateCommand();
                pragma.CommandText = Volatile.Read(ref _cachedPragmas);
                pragma.ExecuteNonQuery();
                if (handle is not null)
                {
                    if (ConfiguredHandles.TryGetValue(handle, out var existing))
                    {
                        existing.CacheSizeKb = cacheKb;
                    }
                    else
                    {
                        var state = new RawHandleState(cacheKb, isPooled: poolPath is not null);
                        ConfiguredHandles.AddOrUpdate(handle, state);
                        if (poolPath is not null)
                        {
                            RegisterPooledHandle(poolPath, state);
                        }
                    }
                }
            }
            var opened = connection;
            connection = null;
            return ValueTask.FromResult<SqliteOpenOutcome>(opened);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            connection?.Dispose();
            return ValueTask.FromResult<SqliteOpenOutcome>(new SqliteBusy(ex.Message));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            connection?.Dispose();
            return ValueTask.FromResult<SqliteOpenOutcome>(new SqliteStorageFailure(ex.Message));
        }
    }

    public static void ClearCollectionStatements(string path)
    {
        var key = Path.GetFullPath(path);
        if (PooledHandleBuckets.TryGetValue(key, out var bucket))
        {
            bucket.DisposeCollectionStatements();
        }
    }

    internal static void ForgetHandleConfiguration(SqliteConnection connection)
    {
        if (connection.Handle is { } handle && ConfiguredHandles.TryGetValue(handle, out var state))
        {
            state.CacheSizeKb = -1;
        }
    }

    public static void ClearPool(string path)
    {
        var key = Path.GetFullPath(path);
        if (PooledHandleBuckets.TryRemove(key, out var bucket))
        {
            bucket.DisposeAllStatements();
        }

        using var connection = new SqliteConnection(BuildPooledConnectionString(path));
        SqliteConnection.ClearPool(connection);
    }

    private static void RegisterPooledHandle(string poolPath, RawHandleState state)
    {
        var key = Path.GetFullPath(poolPath);
        var bucket = PooledHandleBuckets.GetOrAdd(key, static _ => new HandleBucket());
        bucket.Add(state);
    }

    private sealed class HandleBucket
    {
        private readonly Lock _lock = new();
        private readonly List<WeakReference<RawHandleState>> _handles = [];

        public void Add(RawHandleState state)
        {
            lock (_lock)
            {
                if (_handles.Count >= 16)
                {
                    PruneLocked();
                }

                _handles.Add(new WeakReference<RawHandleState>(state));
            }
        }

        public void DisposeCollectionStatements()
        {
            List<RawHandleState>? alive;
            lock (_lock) { alive = CollectAliveLocked(clear: false); }
            if (alive is null) { return; }
            for (var i = 0; i < alive.Count; i++) { alive[i].DisposeCollectionStatements(); }
        }

        public void DisposeAllStatements()
        {
            List<RawHandleState>? alive;
            lock (_lock) { alive = CollectAliveLocked(clear: true); }
            if (alive is null) { return; }
            for (var i = 0; i < alive.Count; i++) { alive[i].DisposeAllStatements(); }
        }

        private List<RawHandleState>? CollectAliveLocked(bool clear)
        {
            List<RawHandleState>? alive = null;
            var writeIdx = 0;
            for (var i = 0; i < _handles.Count; i++)
            {
                if (_handles[i].TryGetTarget(out var state))
                {
                    (alive ??= []).Add(state);
                    if (!clear) { _handles[writeIdx++] = _handles[i]; }
                }
            }

            if (clear) { _handles.Clear(); }
            else if (writeIdx < _handles.Count) { _handles.RemoveRange(writeIdx, _handles.Count - writeIdx); }
            return alive;
        }

        private void PruneLocked()
        {
            var writeIdx = 0;
            for (var i = 0; i < _handles.Count; i++)
            {
                if (_handles[i].TryGetTarget(out _)) { _handles[writeIdx++] = _handles[i]; }
            }

            if (writeIdx < _handles.Count) { _handles.RemoveRange(writeIdx, _handles.Count - writeIdx); }
        }
    }

    public static string BuildPooledConnectionString(string path) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = CommandTimeoutSeconds,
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

    public static ValueTask<SqliteWriteOutcome> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SqliteWriteOutcome>(cancellationToken);
        }

        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            var affected = rented.Command.ExecuteNonQuery();
            return ValueTask.FromResult<SqliteWriteOutcome>(affected);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (SqliteException ex)
        {
            return ValueTask.FromResult(MapWriteError(ex));
        }
        catch (InvalidOperationException ex) when (TransactionDropped(transaction))
        {
            return ValueTask.FromResult<SqliteWriteOutcome>(new SqliteStorageFailure($"SQLite transaction ended externally: {ex.Message}"));
        }
    }

    public static ValueTask<SqliteScalarOutcome> ScalarAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SqliteScalarOutcome>(cancellationToken);
        }

        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            var value = rented.Command.ExecuteScalar();
            return ValueTask.FromResult<SqliteScalarOutcome>(new SqliteScalarValue(value == DBNull.Value ? null : value));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (SqliteException ex)
        {
            return ValueTask.FromResult(MapScalarError(ex));
        }
        catch (InvalidOperationException ex) when (TransactionDropped(transaction))
        {
            return ValueTask.FromResult<SqliteScalarOutcome>(new SqliteStorageFailure($"SQLite transaction ended externally: {ex.Message}"));
        }
    }

    public static async ValueTask<SqliteScalarOutcome> ScalarReadOnlyAsync(
        string path,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqliteConnection(BuildDirectConnectionString(path, SqliteOpenMode.ReadOnly));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await ScalarAsync(connection, null, sql, parameters, cancellationToken).ConfigureAwait(false);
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

    public static ValueTask<SqliteQueryOutcome<T>> QueryAsync<T>(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<SqliteDataReader, T> map,
        Func<T, bool>? keepReading,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SqliteQueryOutcome<T>>(cancellationToken);
        }

        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            using var reader = rented.Command.ExecuteReader();
            var list = new List<T>();
            while (reader.Read())
            {
                var item = map(reader);
                list.Add(item);
                if (keepReading is not null && !keepReading(item))
                {
                    break;
                }
            }
            return ValueTask.FromResult<SqliteQueryOutcome<T>>(list);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return ValueTask.FromResult<SqliteQueryOutcome<T>>(new SqliteBusy(ex.Message));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode)
        {
            return ValueTask.FromResult<SqliteQueryOutcome<T>>(new SqliteStorageFailure(InterruptedMessage));
        }
        catch (SqliteException ex)
        {
            return ValueTask.FromResult<SqliteQueryOutcome<T>>(new SqliteStorageFailure(ex.Message));
        }
        catch (InvalidOperationException ex) when (TransactionDropped(transaction))
        {
            return ValueTask.FromResult<SqliteQueryOutcome<T>>(new SqliteStorageFailure($"SQLite transaction ended externally: {ex.Message}"));
        }
    }

    public static ValueTask<SqliteReturningOutcome<T>> ReturningAsync<T>(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<SqliteDataReader, T> map,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SqliteReturningOutcome<T>>(cancellationToken);
        }

        try
        {
            using var rented = RentCommand(connection, transaction, sql, parameters);
            using var reader = rented.Command.ExecuteReader();
            var list = new List<T>(1);
            while (reader.Read())
            {
                list.Add(map(reader));
            }
            return ValueTask.FromResult<SqliteReturningOutcome<T>>(list);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptCode && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (SqliteException ex)
        {
            return ValueTask.FromResult(MapReturningError<T>(ex));
        }
        catch (InvalidOperationException ex) when (TransactionDropped(transaction))
        {
            return ValueTask.FromResult<SqliteReturningOutcome<T>>(new SqliteStorageFailure($"SQLite transaction ended externally: {ex.Message}"));
        }
    }

    public static ValueTask<SqliteWriteOutcome> CommitAsync(
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SqliteWriteOutcome>(cancellationToken);
        }

        try
        {
            transaction.Commit();
            return ValueTask.FromResult<SqliteWriteOutcome>(0);
        }
        catch (SqliteException ex)
        {
            return ValueTask.FromResult(MapWriteError(ex));
        }
        catch (InvalidOperationException ex) when (TransactionDropped(transaction))
        {
            return ValueTask.FromResult<SqliteWriteOutcome>(new SqliteStorageFailure($"SQLite transaction ended externally: {ex.Message}"));
        }
    }

    private static bool TransactionDropped(SqliteTransaction? transaction)
    {
        if (transaction?.Connection is not { } connection || connection.Handle is not { } handle)
        {
            return false;
        }

        return raw.sqlite3_get_autocommit(handle) != 0;
    }

    public static ValueTask RollbackQuietlyAsync(SqliteTransaction transaction)
    {
        try
        {
            transaction.Rollback();
        }
        catch (SqliteException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        return ValueTask.CompletedTask;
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

    private static string BuildDirectConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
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

        public void Dispose() { if (owned) { Command.Dispose(); } }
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
