using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.StorageMigration;

public sealed partial class StorageMigrationWorker(
    DocumentEngine engine,
    ServerConfig serverConfig,
    TimeProvider timeProvider,
    ILogger<StorageMigrationWorker> logger) : BackgroundService
{
    public const string DelaySecondsVariable = "TS_STORAGE_MIGRATION_DELAY_SECONDS";

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ClusterInitialDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StandaloneInitialDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ClusterBatchPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StandaloneBatchPause = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan ClusterInterDatabasePause = TimeSpan.FromSeconds(2);

    private readonly Lock _queueLock = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly Queue<string> _queue = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private IDisposable[] _subscriptions = [];
    private bool _disposed;

    public void Enqueue(string databaseKey)
    {
        if (string.IsNullOrEmpty(databaseKey))
        {
            return;
        }

        lock (_queueLock)
        {
            if (_disposed || !_queued.Add(databaseKey))
            {
                return;
            }

            _queue.Enqueue(databaseKey);
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _subscriptions =
        [
            engine.AddDatabaseRestoredListener(restored => Enqueue(restored.DatabaseKey)),
            engine.AddDatabaseOpenedListener(opened =>
            {
                if (opened.Hydrated)
                {
                    Enqueue(opened.DatabaseKey);
                }
            }),
        ];
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeSubscriptions();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        DisposeSubscriptions();
        lock (_queueLock)
        {
            if (!_disposed)
            {
                _disposed = true;
                _signal.Dispose();
            }
        }

        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var hasPeers = serverConfig.PeersFile is not null || serverConfig.Regions.Count > 1;
        var initialDelay = ResolveInitialDelay(hasPeers);
        var batchPause = hasPeers ? ClusterBatchPause : StandaloneBatchPause;
        var interDatabasePause = hasPeers ? ClusterInterDatabasePause : TimeSpan.Zero;
        var nextSweepAt = DateTimeOffset.MinValue;

        try
        {
            if (initialDelay > TimeSpan.Zero)
            {
                await Task.Delay(initialDelay, timeProvider, stoppingToken).ConfigureAwait(false);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                if (timeProvider.GetUtcNow() >= nextSweepAt)
                {
                    EnqueueSweepTargets();
                    nextSweepAt = timeProvider.GetUtcNow() + SweepInterval;
                }

                var processedAny = false;
                while (TryDequeue(out var databaseKey))
                {
                    if (processedAny && interDatabasePause > TimeSpan.Zero)
                    {
                        await Task.Delay(interDatabasePause, timeProvider, stoppingToken).ConfigureAwait(false);
                    }

                    processedAny = true;
                    await MigrateOneAsync(databaseKey, batchPause, stoppingToken).ConfigureAwait(false);
                }

                await WaitForNextWorkAsync(nextSweepAt, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private static TimeSpan ResolveInitialDelay(bool hasPeers)
    {
        var raw = Environment.GetEnvironmentVariable(DelaySecondsVariable);
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
        {
            return TimeSpan.FromSeconds(parsed);
        }

        return hasPeers ? ClusterInitialDelay : StandaloneInitialDelay;
    }

    private void EnqueueSweepTargets()
    {
        var stores = PlatformReplication.Stores;
        for (var i = 0; i < stores.Count; i++)
        {
            Enqueue(stores[i]);
        }

        var hot = engine.ListHotDatabases();
        for (var i = 0; i < hot.Count; i++)
        {
            Enqueue(hot[i].DatabaseKey);
        }

        var local = engine.ListDatabaseKeys();
        for (var i = 0; i < local.Count; i++)
        {
            Enqueue(local[i]);
        }
    }

    private bool TryDequeue(out string databaseKey)
    {
        lock (_queueLock)
        {
            if (_queue.Count == 0)
            {
                databaseKey = string.Empty;
                return false;
            }

            databaseKey = _queue.Dequeue();
            _queued.Remove(databaseKey);
            return true;
        }
    }

    private async ValueTask MigrateOneAsync(string databaseKey, TimeSpan batchPause, CancellationToken stoppingToken)
    {
        try
        {
            var outcome = await engine.MigrateDatabaseStorageAsync(databaseKey, batchPause, stoppingToken).ConfigureAwait(false);
            switch (outcome)
            {
                case StorageMigrationReport report when !report.AlreadyCurrent:
                    LogMigrated(
                        logger,
                        report.DatabaseKey,
                        report.RowsCompressed,
                        report.OpLogRowsCompressed,
                        report.QueueRowsCompressed,
                        report.FtsTablesConverted,
                        report.Vacuumed,
                        report.BytesBefore,
                        report.BytesAfter);
                    break;
                case StorageMigrationReport:
                case StorageMigrationCold:
                    break;
                case StorageFailure failure:
                    LogMigrationFailed(logger, databaseKey, failure.Detail);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && stoppingToken.IsCancellationRequested))
        {
            LogMigrationFailed(logger, databaseKey, ex.Message);
        }
    }

    private async ValueTask WaitForNextWorkAsync(DateTimeOffset nextSweepAt, CancellationToken stoppingToken)
    {
        var remaining = nextSweepAt - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        using var delayCts = new CancellationTokenSource(remaining, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, delayCts.Token);
        try
        {
            await _signal.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void DisposeSubscriptions()
    {
        var subscriptions = Interlocked.Exchange(ref _subscriptions, []);
        for (var i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].Dispose();
        }
    }

    [LoggerMessage(EventId = 7180, Level = LogLevel.Information, Message = "Migrated storage format for {DatabaseKey}: {RowsCompressed} doc rows, {OpLogRowsCompressed} oplog rows, {QueueRowsCompressed} queue rows, {FtsTablesConverted} FTS tables, vacuumed={Vacuumed}, bytes {BytesBefore} -> {BytesAfter}")]
    private static partial void LogMigrated(
        ILogger logger,
        string databaseKey,
        long rowsCompressed,
        long opLogRowsCompressed,
        long queueRowsCompressed,
        int ftsTablesConverted,
        bool vacuumed,
        long bytesBefore,
        long bytesAfter);

    [LoggerMessage(EventId = 7181, Level = LogLevel.Warning, Message = "Storage migration failed for {DatabaseKey}: {Detail}")]
    private static partial void LogMigrationFailed(ILogger logger, string databaseKey, string detail);
}

internal static class SqliteVacuumGuard
{
    internal const long MaxAutoVacuumBytes = 512L * 1024 * 1024;
    internal const long ReserveHeadroomBytes = 256L * 1024 * 1024;
    internal const int VacuumCommandTimeoutSeconds = 120;

    internal static async ValueTask<bool> TryConvertOrVacuumAsync(
        SqliteConnection conn,
        string databasePath,
        bool runEvenIfIncremental,
        bool restoreTempStoreMemory,
        CancellationToken cancellationToken)
    {
        bool isIncremental;
        try
        {
            await using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA auto_vacuum;";
            pragma.CommandTimeout = VacuumCommandTimeoutSeconds;
            var mode = await pragma.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            isIncremental = mode is long current && current == 2;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 9)
        {
            return false;
        }

        if (isIncremental && !runEvenIfIncremental)
        {
            return true;
        }

        if (!TryReadFileSizes(databasePath, out var mainBytes, out var walBytes))
        {
            return false;
        }

        if (mainBytes > MaxAutoVacuumBytes)
        {
            if (isIncremental)
            {
                try
                {
                    await using var inc = conn.CreateCommand();
                    inc.CommandText = "PRAGMA incremental_vacuum(512);";
                    inc.CommandTimeout = VacuumCommandTimeoutSeconds;
                    await inc.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 9)
                {
                    return false;
                }
            }

            return true;
        }

        if (!HasDiskHeadroom(databasePath, mainBytes, walBytes))
        {
            return false;
        }

        var changedTempStore = false;
        try
        {
            await using var tempFile = conn.CreateCommand();
            tempFile.CommandText = "PRAGMA temp_store = FILE;";
            tempFile.CommandTimeout = VacuumCommandTimeoutSeconds;
            await tempFile.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            changedTempStore = true;

            await using var vac = conn.CreateCommand();
            vac.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;";
            vac.CommandTimeout = VacuumCommandTimeoutSeconds;
            await vac.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 9)
        {
            return false;
        }
        finally
        {
            if (changedTempStore && restoreTempStoreMemory && conn.State == ConnectionState.Open)
            {
                try
                {
                    await using var restore = conn.CreateCommand();
                    restore.CommandText = "PRAGMA temp_store = MEMORY;";
                    restore.CommandTimeout = 10;
                    await restore.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (SqliteException)
                {
                }
            }
        }
    }

    private static bool TryReadFileSizes(string databasePath, out long mainBytes, out long walBytes)
    {
        mainBytes = 0L;
        walBytes = 0L;
        try
        {
            var main = new FileInfo(databasePath);
            mainBytes = main.Exists ? main.Length : 0L;
            var wal = new FileInfo($"{databasePath}-wal");
            walBytes = wal.Exists ? wal.Length : 0L;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasDiskHeadroom(string databasePath, long mainBytes, long walBytes)
    {
        if (walBytes > long.MaxValue / 4)
        {
            return false;
        }

        var dbFree = TryGetAvailableFreeSpace(databasePath);
        var requiredDb = mainBytes * 3 + walBytes + ReserveHeadroomBytes;
        if (dbFree is null || dbFree.Value <= requiredDb)
        {
            return false;
        }

        var tempFree = TryGetAvailableFreeSpace(Path.GetTempPath());
        var requiredTemp = mainBytes + ReserveHeadroomBytes;
        return tempFree is not null && tempFree.Value > requiredTemp;
    }

    private static long? TryGetAvailableFreeSpace(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var target = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
            {
                target = Path.GetPathRoot(fullPath);
            }

            if (string.IsNullOrEmpty(target))
            {
                return null;
            }

            var drive = new DriveInfo(target);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
