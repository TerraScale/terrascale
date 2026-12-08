using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore : IServerInitializer, IDisposable, IAsyncDisposable
{
    private const int BlobStateLocal = 0;
    private const int BlobStateRemote = 1;
    private const int BlobStatePendingDelete = 3;
    private const int StatsChunkSize = 500;
    private const int DefaultOpLogKeepMinRows = 10_000;
    private const int MaxCachedProjectStats = 16_384;
    private const int MaxCachedBuckets = 8_192;
    private const int MaxCachedObjects = 65_536;
    private const int MaxTrackedTombstones = 4_096;
    private static readonly TimeSpan DefaultOpLogRetention = TimeSpan.FromDays(7);

    private readonly record struct ObjectNameKey(string ProjectId, string BucketName, string Key) : IEquatable<ObjectNameKey>
    {
        public bool Equals(ObjectNameKey other) =>
            string.Equals(ProjectId, other.ProjectId, StringComparison.Ordinal)
            && string.Equals(BucketName, other.BucketName, StringComparison.Ordinal)
            && string.Equals(Key, other.Key, StringComparison.Ordinal);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(ProjectId),
                StringComparer.Ordinal.GetHashCode(BucketName),
                StringComparer.Ordinal.GetHashCode(Key));
    }

    private sealed record CachedBucketState(FileBucketRecord Identity, bool ObjectsComplete);

    private readonly ServerConfig _serverConfig;
    private readonly FileCatalogDb _db;
    private readonly DocumentEngine _engine;
    private readonly ObjectStoreClient _objectStore;
    private readonly StorageConfig _storageConfig;
    private readonly PlatformEventBus _events;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FileCatalogStore> _logger;
    private readonly HybridLogicalClock _clock;
    private readonly string _nodeId;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentDictionary<string, ProjectFileStats> _projectStatsCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ProjectId, string BucketName), CachedBucketState> _bucketsByName =
        new(OrdinalPairComparer.Instance);
    private readonly ConcurrentDictionary<string, (string ProjectId, string BucketName)> _bucketKeyById =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ObjectNameKey, FileObjectRecord> _objectsByName = new();
    private readonly ConcurrentDictionary<(string BucketId, string Key), FileObjectRecord> _objectsByBucketId =
        new(OrdinalPairComparer.Instance);
    private readonly HashSet<(string BucketId, string Key)> _tombstones = new(OrdinalPairComparer.Instance);
    private long _projectStatsEpoch;
    private long _catalogCacheEpoch;
    private int _cachedObjectCount;
    private bool _tombstonesTracked;
    private IDisposable? _eventSubscription;
    private Action? _jobSignal;
    private int _disposed;

    public FileCatalogStore(
        ServerConfig serverConfig,
        DocumentEngine engine,
        ObjectStoreClient objectStore,
        StorageConfig storageConfig,
        PlatformEventBus events,
        TimeProvider timeProvider,
        ILogger<FileCatalogStore> logger)
    {
        ArgumentNullException.ThrowIfNull(serverConfig);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(objectStore);
        ArgumentNullException.ThrowIfNull(storageConfig);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _serverConfig = serverConfig;
        _db = new FileCatalogDb(serverConfig);
        _engine = engine;
        _objectStore = objectStore;
        _storageConfig = storageConfig;
        _events = events;
        _timeProvider = timeProvider;
        _logger = logger;
        _clock = new HybridLogicalClock(timeProvider);
        _nodeId = serverConfig.Node;
    }

    public string DatabasePath => _db.DatabasePath;

    public void SetJobSignal(Action signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        Volatile.Write(ref _jobSignal, signal);
    }

    int IServerInitializer.Order => 5;

    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.InitializeAsync(cancellationToken);
            await SeedClockAsync(cancellationToken);
            var migrated = await MigrateFromSystemStoreAsync(cancellationToken);
            var migrationFailure = migrated switch
            {
                bool => null,
                FileCatalogStorageError err => err.Message,
            };
            if (migrationFailure is not null)
            {
                return new StartupFailed(nameof(FileCatalogStore), migrationFailure);
            }

            if (Volatile.Read(ref _eventSubscription) is null)
            {
                var sub = _events.Subscribe(HandlePlatformEvent);
                if (Interlocked.CompareExchange(ref _eventSubscription, sub, null) is not null)
                {
                    sub.Dispose();
                }
            }

            return new StartupReady();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return new StartupFailed(nameof(FileCatalogStore), ex.Message);
        }
    }

    public async ValueTask<CatalogUnitOutcome> CheckpointAsync(CancellationToken cancellationToken, bool truncate = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        var pruned = await PruneOpLogAsync(DefaultOpLogRetention, DefaultOpLogKeepMinRows, cancellationToken);
        var pruneError = pruned switch
        {
            bool => null,
            FileCatalogStorageError err => err.Message,
        };
        if (pruneError is not null)
        {
            LogCatalogReadWarning(_logger, nameof(PruneOpLogAsync), pruneError);
        }

        return await _db.CheckpointAsync(cancellationToken, truncate);
    }

    public bool TryGetCachedProjectsBytes(IReadOnlyList<string> projectIds, out long totalBytes)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        long sum = 0;
        for (var i = 0; i < projectIds.Count; i++)
        {
            if (!_projectStatsCache.TryGetValue(projectIds[i], out var stats))
            {
                totalBytes = 0;
                return false;
            }

            sum += stats.TotalBytes;
        }

        totalBytes = sum;
        return true;
    }

    public ValueTask<CatalogProjectStatsOutcome> GetProjectStatsAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        if (_projectStatsCache.TryGetValue(projectId, out var cached))
        {
            return ValueTask.FromResult<CatalogProjectStatsOutcome>(cached);
        }

        var epoch = Interlocked.Read(ref _projectStatsEpoch);
        return _db.ReadAsync<CatalogProjectStatsOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT bucket_count, object_count, total_bytes
                    FROM project_storage_stats
                    WHERE project_id = @projectId
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                var stats = await reader.ReadAsync(ct)
                    ? new ProjectFileStats(projectId, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
                    : new ProjectFileStats(projectId, 0, 0, 0);
                StoreProjectStatsOnRead(stats, epoch);
                return stats;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogProjectsStatsOutcome> GetProjectsStatsAsync(
        IReadOnlyList<string> projectIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        if (projectIds.Count == 0)
        {
            return ValueTask.FromResult<CatalogProjectsStatsOutcome>(Array.Empty<ProjectFileStats>());
        }

        var allCached = true;
        var cachedResults = new ProjectFileStats[projectIds.Count];
        for (var i = 0; i < projectIds.Count; i++)
        {
            if (_projectStatsCache.TryGetValue(projectIds[i], out var item))
            {
                cachedResults[i] = item;
            }
            else
            {
                allCached = false;
                break;
            }
        }

        if (allCached)
        {
            return ValueTask.FromResult<CatalogProjectsStatsOutcome>(cachedResults);
        }

        var epoch = Interlocked.Read(ref _projectStatsEpoch);
        return _db.ReadAsync<CatalogProjectsStatsOutcome>(
            async (conn, ct) =>
            {
                var found = new Dictionary<string, ProjectFileStats>(StringComparer.Ordinal);
                for (var offset = 0; offset < projectIds.Count; offset += StatsChunkSize)
                {
                    var count = Math.Min(StatsChunkSize, projectIds.Count - offset);
                    await using var cmd = conn.CreateCommand();
                    var sb = new StringBuilder("SELECT project_id, bucket_count, object_count, total_bytes FROM project_storage_stats WHERE project_id IN (");
                    for (var i = 0; i < count; i++)
                    {
                        if (i > 0)
                        {
                            sb.Append(", ");
                        }

                        var paramName = "@p" + i.ToString(CultureInfo.InvariantCulture);
                        sb.Append(paramName);
                        cmd.Parameters.AddWithValue(paramName, projectIds[offset + i]);
                    }

                    sb.Append(");");
                    cmd.CommandText = sb.ToString();
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        var id = reader.GetString(0);
                        found[id] = new ProjectFileStats(id, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
                    }
                }

                var results = new ProjectFileStats[projectIds.Count];
                for (var i = 0; i < projectIds.Count; i++)
                {
                    var id = projectIds[i];
                    var stats = found.TryGetValue(id, out var existing) ? existing : new ProjectFileStats(id, 0, 0, 0);
                    results[i] = stats;
                    StoreProjectStatsOnRead(stats, epoch);
                }

                return results;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _eventSubscription, null)?.Dispose();
        _shutdownCts.Cancel();
        _db.Dispose();
        _shutdownCts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _eventSubscription, null)?.Dispose();
        try
        {
            _ = await FlushPendingTouchesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogTouchFlushFailed(_logger, ex);
        }

        await _shutdownCts.CancelAsync();
        await _db.DisposeAsync();
        _shutdownCts.Dispose();
    }

    private async ValueTask SeedClockAsync(CancellationToken cancellationToken)
    {
        var (maxHlc, hasTombstones) = await _db.ReadAsync<(long, bool)>(
            async (conn, ct) =>
            {
                long hlc;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        """
                        SELECT MAX(hlc) FROM (
                            SELECT COALESCE(MAX(hlc), 0) AS hlc FROM file_oplog
                            UNION ALL
                            SELECT COALESCE(MAX(hlc), 0) AS hlc FROM objects
                            UNION ALL
                            SELECT COALESCE(MAX(hlc), 0) AS hlc FROM object_tombstones
                        );
                        """;
                    var scalar = await cmd.ExecuteScalarAsync(ct);
                    hlc = scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                }

                var tombstonesPresent = true;
                await using (var tombCmd = conn.CreateCommand())
                {
                    tombCmd.CommandText = "SELECT EXISTS(SELECT 1 FROM object_tombstones LIMIT 1);";
                    var tombScalar = await tombCmd.ExecuteScalarAsync(ct);
                    tombstonesPresent = tombScalar is not null and not DBNull && Convert.ToInt64(tombScalar, CultureInfo.InvariantCulture) != 0;
                }

                return (hlc, tombstonesPresent);
            },
            static _ => (0L, true),
            cancellationToken);
        if (maxHlc > 0)
        {
            _clock.SeedFrom(maxHlc);
        }

        _tombstonesTracked = !hasTombstones;
    }

    private void NotifyJobsEnqueued()
    {
        Volatile.Read(ref _jobSignal)?.Invoke();
    }

    private void HandlePlatformEvent(PlatformEvent platformEvent)
    {
        var deletedProjectId = platformEvent switch
        {
            ProjectDeletedEvent deleted => deleted.ProjectId,
            FileUploadedEvent => null,
            FileDeletedEvent => null,
            BackupCompletedEvent => null,
            BackupFailedEvent => null,
            BackupRestoredEvent => null,
            BackupDeletedEvent => null,
            BillingUpdatedEvent => null,
            Infrastructure.DatabaseDeletedEvent => null,
        };
        if (deletedProjectId is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = PurgeDeletedProjectBackgroundAsync(deletedProjectId);
    }

    private async Task PurgeDeletedProjectBackgroundAsync(string projectId)
    {
        try
        {
            var outcome = await DeleteProjectFilesAsync(projectId, _shutdownCts.Token);
            var failure = outcome switch
            {
                bool => null,
                FileCatalogStorageError err => err.Message,
            };
            if (failure is not null)
            {
                LogProjectPurgeFailed(_logger, projectId, failure);
            }
            else
            {
                NotifyJobsEnqueued();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProjectPurgeFailed(_logger, projectId, ex.Message);
        }
    }

    private async ValueTask<bool> DecrementBlobAndQueueDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string blobId,
        int decrementBy,
        long nowMs,
        CancellationToken cancellationToken)
    {
        long remaining;
        string storageKey;
        int state;
        await using (var decCmd = conn.CreateCommand())
        {
            decCmd.Transaction = tx;
            decCmd.CommandText =
                """
                UPDATE blobs
                SET ref_count = MAX(0, ref_count - @dec)
                WHERE blob_id = @blobId
                RETURNING ref_count, storage_key, state;
                """;
            decCmd.Parameters.AddWithValue("@dec", decrementBy);
            decCmd.Parameters.AddWithValue("@blobId", blobId);
            await using var reader = await decCmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return false;
            }

            remaining = reader.GetInt64(0);
            storageKey = reader.GetString(1);
            state = reader.GetInt32(2);
        }

        if (remaining > 0 || state == BlobStatePendingDelete)
        {
            return false;
        }

        await using (var markCmd = conn.CreateCommand())
        {
            markCmd.Transaction = tx;
            markCmd.CommandText = "UPDATE blobs SET state = @state WHERE blob_id = @blobId;";
            markCmd.Parameters.AddWithValue("@state", BlobStatePendingDelete);
            markCmd.Parameters.AddWithValue("@blobId", blobId);
            await markCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await EnqueueJobLockedAsync(conn, tx, StorageJobKind.DeleteBlob, storageKey, blobId, nowMs, cancellationToken);
        return true;
    }

    private async ValueTask EnqueueJobLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        StorageJobKind kind,
        string targetKey,
        string? payload,
        long nextAttemptMs,
        CancellationToken cancellationToken)
    {
        var jobId = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO storage_jobs (job_id, kind, target_key, payload, attempts, next_attempt_ms, last_error)
            VALUES (@jobId, @kind, @targetKey, @payload, 0, @nextAttemptMs, NULL);
            """;
        cmd.Parameters.AddWithValue("@jobId", jobId);
        cmd.Parameters.AddWithValue("@kind", (int)kind);
        cmd.Parameters.AddWithValue("@targetKey", targetKey);
        cmd.Parameters.AddWithValue("@payload", payload is null ? DBNull.Value : payload);
        cmd.Parameters.AddWithValue("@nextAttemptMs", nextAttemptMs);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask AppendOpLogAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long hlc,
        string originNode,
        FileOpKind kind,
        string projectId,
        string bucketId,
        string? objectKey,
        string? blobId,
        string? storageKey,
        string? payloadJson,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO file_oplog (hlc, origin_node, op_kind, project_id, bucket_id, object_key, blob_id, storage_key, payload_json)
            VALUES (@hlc, @originNode, @opKind, @projectId, @bucketId, @objectKey, @blobId, @storageKey, @payloadJson);
            """;
        cmd.Parameters.AddWithValue("@hlc", hlc);
        cmd.Parameters.AddWithValue("@originNode", originNode);
        cmd.Parameters.AddWithValue("@opKind", (int)kind);
        cmd.Parameters.AddWithValue("@projectId", projectId);
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        cmd.Parameters.AddWithValue("@objectKey", objectKey is null ? DBNull.Value : objectKey);
        cmd.Parameters.AddWithValue("@blobId", blobId is null ? DBNull.Value : blobId);
        cmd.Parameters.AddWithValue("@storageKey", storageKey is null ? DBNull.Value : storageKey);
        cmd.Parameters.AddWithValue("@payloadJson", payloadJson is null ? DBNull.Value : payloadJson);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    [LoggerMessage(EventId = 4151, Level = LogLevel.Error, Message = "Failed to purge files for deleted project {ProjectId}: {Reason}")]
    private static partial void LogProjectPurgeFailed(ILogger logger, string projectId, string reason);

    [LoggerMessage(EventId = 4152, Level = LogLevel.Warning, Message = "Failed to flush pending local cache access timestamps during shutdown")]
    private static partial void LogTouchFlushFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4153, Level = LogLevel.Information, Message = "Migrated {Buckets} buckets and {Objects} objects from legacy system store into file catalog")]
    private static partial void LogLegacyMigrationCompleted(ILogger logger, int buckets, int objects);

    [LoggerMessage(EventId = 4154, Level = LogLevel.Warning, Message = "File catalog metric query {Operation} failed: {Reason}")]
    private static partial void LogCatalogReadWarning(ILogger logger, string operation, string reason);
}
