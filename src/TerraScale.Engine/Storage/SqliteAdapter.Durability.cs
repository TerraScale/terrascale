using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using SQLitePCL;
using TerraScale.Storage;

namespace TerraScale.Engine.Storage;

internal sealed class CommandDeadline : IDisposable
{
    private static readonly int MaxPooledTimers = Math.Max(8, Environment.ProcessorCount * 4);
    private static readonly ConcurrentBag<CancellationTokenSource> TimerPool = [];
    private static int _pooledTimers;

    private readonly CancellationTokenSource _timer;
    private readonly CancellationTokenSource? _linked;
    private readonly CancellationToken _token;
    private readonly CancellationTokenRegistration _registration;
    private readonly bool _pooledTimer;
    private bool _disposed;

    public CommandDeadline(SqliteConnection connection, TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken = default)
    {
        if (ReferenceEquals(timeProvider, TimeProvider.System))
        {
            _timer = RentTimer(timeout);
            _pooledTimer = true;
        }
        else
        {
            _timer = new CancellationTokenSource(timeout, timeProvider);
            _pooledTimer = false;
        }

        if (cancellationToken.CanBeCanceled)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(_timer.Token, cancellationToken);
            _token = _linked.Token;
        }
        else
        {
            _linked = null;
            _token = _timer.Token;
        }

        _registration = _token.Register(static state => Interrupt(state as SqliteConnection), connection);
    }

    public CancellationToken Token => _token;

    public bool Expired => _timer.IsCancellationRequested;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _registration.Dispose();
        _linked?.Dispose();
        if (_pooledTimer)
        {
            ReturnTimer(_timer);
        }
        else
        {
            _timer.Dispose();
        }
    }

    private static CancellationTokenSource RentTimer(TimeSpan timeout)
    {
        CancellationTokenSource cts;
        if (TimerPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledTimers);
            cts = pooled;
        }
        else
        {
            cts = new CancellationTokenSource();
        }

        cts.CancelAfter(timeout);
        return cts;
    }

    private static void ReturnTimer(CancellationTokenSource cts)
    {
        if (cts.TryReset())
        {
            if (Interlocked.Increment(ref _pooledTimers) <= MaxPooledTimers)
            {
                TimerPool.Add(cts);
                return;
            }

            Interlocked.Decrement(ref _pooledTimers);
        }

        cts.Dispose();
    }

    private static void Interrupt(SqliteConnection? connection)
    {
        if (connection is { State: System.Data.ConnectionState.Open, Handle: { } handle })
        {
            raw.sqlite3_interrupt(handle);
        }
    }
}

internal static partial class SqliteAdapter
{
    private const int BackupPagesPerStep = 4096;

    private const int PacedPagesPerStep = 256;

    private const long PacedStepBytes = PacedPagesPerStep * 4096L;

    private const int BackupBusyRetries = 500;

    private static readonly TimeSpan BackupBusyDelay = TimeSpan.FromMilliseconds(10);

    public static void FlushToDisk(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        stream.Flush(flushToDisk: true);
    }

    public static async ValueTask<bool> CheckpointTruncateQuietlyAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            await using var connection = new SqliteConnection(BuildDirectConnectionString(path, SqliteOpenMode.ReadWrite));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var checkpoint = await CheckpointAsync(connection, truncate: true, cancellationToken).ConfigureAwait(false);
            return checkpoint switch
            {
                SqliteCheckpointed done => done.Complete,
                SqliteBusy => false,
                SqliteStorageFailure => false,
            };
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async ValueTask<SqliteRestoreOutcome?> DrainTargetWalAsync(string targetDbPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(targetDbPath) || !File.Exists($"{targetDbPath}-wal"))
        {
            return null;
        }

        try
        {
            await using var connection = new SqliteConnection(BuildDirectConnectionString(targetDbPath, SqliteOpenMode.ReadWrite));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var checkpoint = await CheckpointCoreAsync(connection, true, "PRAGMA busy_timeout = 5000;", cancellationToken).ConfigureAwait(false);
            return checkpoint switch
            {
                SqliteCheckpointed { Complete: true } => (SqliteRestoreOutcome?)null,
                SqliteCheckpointed => new SqliteBusy("The live database WAL is still in use. Retry restore."),
                SqliteBusy busy => busy,
                SqliteStorageFailure failure => failure,
            };
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(ex.Message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure($"The live database WAL could not be checkpointed before restore: {ex.Message}");
        }
    }

    public static ValueTask<SqliteBackupOutcome> BackupSteppedAsync(
        SqliteConnection source,
        string destinationPath,
        TimeProvider timeProvider,
        bool durable,
        CancellationToken cancellationToken) =>
        BackupSteppedAsync(source, destinationPath, timeProvider, durable, scrubSql: null, paced: null, cancellationToken);

    public static async ValueTask<SqliteBackupOutcome> BackupSteppedAsync(
        SqliteConnection source,
        string destinationPath,
        TimeProvider timeProvider,
        bool durable,
        string? scrubSql,
        Func<SafeFileHandle, long, CancellationToken, ValueTask>? paced,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        var completed = false;
        try
        {
            if (Path.GetDirectoryName(fullPath) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            await using (var destination = new SqliteConnection(BuildDirectConnectionString(tempPath, SqliteOpenMode.ReadWriteCreate)))
            {
                await destination.OpenAsync(cancellationToken).ConfigureAwait(false);
                if (!durable)
                {
                    using var syncOff = destination.CreateCommand();
                    syncOff.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = OFF;";
                    await syncOff.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var stepped = await StepBackupAsync(source, destination, tempPath, timeProvider, paced, cancellationToken).ConfigureAwait(false);
                if (stepped is { } failure)
                {
                    return failure;
                }

                if (scrubSql is not null)
                {
                    using var scrub = destination.CreateCommand();
                    scrub.CommandText = $"PRAGMA secure_delete = ON; {scrubSql}";
                    await scrub.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                using var pragma = destination.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode = DELETE;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (durable)
            {
                FlushToDisk(tempPath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite: true);
            completed = true;
            if (durable && Path.GetDirectoryName(fullPath) is { Length: > 0 } parentDir)
            {
                DurableFiles.SyncDirectory(parentDir);
            }

            return new SqliteBackupCompleted(fullPath, new FileInfo(fullPath).Length);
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
            if (!completed)
            {
                DeleteQuietly(tempPath);
                DeleteQuietly($"{tempPath}-journal");
            }
        }
    }

    public static async ValueTask<SqliteStorageFailure?> ScrubCopyAsync(string path, string table, string scrubSql, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqliteConnection(BuildDirectConnectionString(path, SqliteOpenMode.ReadWrite));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}';";
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not > 0L)
            {
                return null;
            }

            command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {table});";
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is > 0L)
            {
                command.CommandText = $"PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY; PRAGMA secure_delete = ON; {scrubSql}";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new SqliteStorageFailure(ex.Message);
        }
    }

    private static async ValueTask<SqliteBackupOutcome?> StepBackupAsync(
        SqliteConnection source,
        SqliteConnection destination,
        string destinationPath,
        TimeProvider timeProvider,
        Func<SafeFileHandle, long, CancellationToken, ValueTask>? paced,
        CancellationToken cancellationToken)
    {
        var backup = raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup is null || backup.IsInvalid)
        {
            return new SqliteStorageFailure($"SQLite backup could not start: {raw.sqlite3_errmsg(destination.Handle).utf8_to_string()}");
        }

        try
        {
            using var written = paced is null ? null : File.OpenHandle(destinationPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var busyRetries = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rc = raw.sqlite3_backup_step(backup, paced is null ? BackupPagesPerStep : PacedPagesPerStep);
                if (rc == raw.SQLITE_DONE)
                {
                    return null;
                }

                if (rc == raw.SQLITE_OK)
                {
                    await Task.Yield();
                    if (paced is not null && written is not null)
                    {
                        await paced(written, PacedStepBytes, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                if ((rc == raw.SQLITE_BUSY || rc == raw.SQLITE_LOCKED) && busyRetries++ < BackupBusyRetries)
                {
                    await Task.Delay(BackupBusyDelay, timeProvider, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var message = raw.sqlite3_errstr(rc).utf8_to_string();
                return rc == raw.SQLITE_BUSY || rc == raw.SQLITE_LOCKED
                    ? new SqliteBusy($"SQLite backup step stayed busy: {message}")
                    : new SqliteStorageFailure($"SQLite backup step failed: {message}");
            }
        }
        finally
        {
            raw.sqlite3_backup_finish(backup);
        }
    }
}

internal static partial class SqliteAdapter
{
    public static async ValueTask<SqliteQueryOutcome<long>> ReadSnapshotMaxHlcAsync(string path, long deletedHlc, CancellationToken cancellationToken)
    {
        if (ValidateSnapshotFile(path) is { } invalid)
        {
            return invalid;
        }

        try
        {
            await using var connection = new SqliteConnection(BuildDirectConnectionString(path, SqliteOpenMode.ReadOnly));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT MAX(r.hlc, CASE WHEN @deleted > 0 AND r.hlc <= @deleted
                        AND (r.epoch > 0 OR EXISTS (SELECT 1 FROM _ts_oplog WHERE hlc <= @deleted AND superseded = 0)) THEN 0
                    ELSE (SELECT COALESCE(MAX(hlc), 0) FROM _ts_oplog) END)
                FROM (SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = 'restored_hlc'), 0) AS hlc,
                    COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = 'restore_epoch'), 0) AS epoch) r;
                """;
            command.Parameters.AddWithValue("@deleted", deletedHlc);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return new[] { value is long hlc ? hlc : 0L };
        }
        catch (SqliteException ex) when (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { 0L };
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
