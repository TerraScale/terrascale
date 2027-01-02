using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    private static readonly TimeSpan ClusterBatchPause = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StandaloneBatchPause = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan ClusterInterDatabasePause = TimeSpan.FromSeconds(5);
    private const int MaxBusyRetriesPerSweep = 3;

    private readonly Lock _queueLock = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly Queue<string> _queue = new();
    private readonly Dictionary<string, int> _busyRetries = new(StringComparer.Ordinal);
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
        lock (_queueLock)
        {
            _busyRetries.Clear();
        }

        var platform = new HashSet<string>(StringComparer.Ordinal);
        var stores = PlatformReplication.Stores;
        for (var i = 0; i < stores.Count; i++)
        {
            platform.Add(stores[i]);
            Enqueue(stores[i]);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<(ulong Order, string DatabaseKey)>();
        var hot = engine.ListHotDatabases();
        for (var i = 0; i < hot.Count; i++)
        {
            var key = hot[i].DatabaseKey;
            if (!platform.Contains(key) && seen.Add(key))
            {
                candidates.Add((ComputeSweepOrder(serverConfig.Node, key), key));
            }
        }

        var local = engine.ListDatabaseKeys();
        for (var i = 0; i < local.Count; i++)
        {
            var key = local[i];
            if (!platform.Contains(key) && seen.Add(key))
            {
                candidates.Add((ComputeSweepOrder(serverConfig.Node, key), key));
            }
        }

        candidates.Sort(static (left, right) =>
        {
            var byHash = left.Order.CompareTo(right.Order);
            return byHash != 0 ? byHash : StringComparer.Ordinal.Compare(left.DatabaseKey, right.DatabaseKey);
        });

        for (var i = 0; i < candidates.Count; i++)
        {
            Enqueue(candidates[i].DatabaseKey);
        }
    }

    private static ulong ComputeSweepOrder(string node, string databaseKey)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var input = $"{node}:{databaseKey}";
        SHA256.HashData(Encoding.UTF8.GetBytes(input), hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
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
                case StorageFailure { Kind: StorageContended } failure:
                    if (TryRequeueBusy(databaseKey))
                    {
                        break;
                    }

                    LogMigrationFailed(logger, databaseKey, failure.Detail);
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

    private bool TryRequeueBusy(string databaseKey)
    {
        lock (_queueLock)
        {
            if (_disposed)
            {
                return false;
            }

            var retries = _busyRetries.GetValueOrDefault(databaseKey);
            if (retries >= MaxBusyRetriesPerSweep)
            {
                return false;
            }

            _busyRetries[databaseKey] = retries + 1;
            if (_queued.Add(databaseKey))
            {
                _queue.Enqueue(databaseKey);
                if (_signal.CurrentCount == 0)
                {
                    _signal.Release();
                }
            }

            return true;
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
        long pageCount;
        long freelistCount;
        long pageSize;
        try
        {
            var mode = await ReadPragmaLongAsync(conn, "PRAGMA auto_vacuum;", cancellationToken).ConfigureAwait(false);
            isIncremental = mode == 2;
            if (isIncremental && !runEvenIfIncremental)
            {
                return true;
            }

            pageCount = await ReadPragmaLongAsync(conn, "PRAGMA page_count;", cancellationToken).ConfigureAwait(false);
            freelistCount = await ReadPragmaLongAsync(conn, "PRAGMA freelist_count;", cancellationToken).ConfigureAwait(false);
            pageSize = await ReadPragmaLongAsync(conn, "PRAGMA page_size;", cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 9 or 10 or 13)
        {
            return false;
        }

        var liveBytes = ComputeLiveBytes(pageCount, freelistCount, pageSize);
        if (!HasDiskHeadroom(databasePath, liveBytes))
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
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 9 or 10 or 13)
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

    private static async ValueTask<long> ReadPragmaLongAsync(SqliteConnection conn, string sql, CancellationToken cancellationToken)
    {
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = sql;
        pragma.CommandTimeout = VacuumCommandTimeoutSeconds;
        var result = await pragma.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long value ? value : 0L;
    }

    private static long ComputeLiveBytes(long pageCount, long freelistCount, long pageSize)
    {
        if (pageSize <= 0)
        {
            return 0L;
        }

        var livePages = Math.Max(0L, pageCount - freelistCount);
        return livePages <= long.MaxValue / pageSize ? livePages * pageSize : long.MaxValue;
    }

    private static bool HasDiskHeadroom(string databasePath, long liveBytes)
    {
        try
        {
            var dbFree = TryGetAvailableFreeSpace(databasePath);
            var requiredDb = checked(liveBytes * 2 + ReserveHeadroomBytes);
            if (dbFree is null || dbFree.Value <= requiredDb)
            {
                return false;
            }

            var tempDir = Environment.GetEnvironmentVariable("SQLITE_TMPDIR");
            if (string.IsNullOrWhiteSpace(tempDir))
            {
                tempDir = Environment.GetEnvironmentVariable("TMPDIR");
            }

            if (string.IsNullOrWhiteSpace(tempDir))
            {
                tempDir = Path.GetTempPath();
            }

            var tempFree = TryGetAvailableFreeSpace(tempDir);
            var requiredTemp = checked(liveBytes + ReserveHeadroomBytes);
            return tempFree is not null && tempFree.Value > requiredTemp;
        }
        catch (OverflowException)
        {
            return false;
        }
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
