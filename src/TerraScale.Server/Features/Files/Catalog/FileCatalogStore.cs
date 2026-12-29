using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore : IServerInitializer, IDisposable, IAsyncDisposable
{
    public const string BookmarkDatabaseKey = "__files";

    private const int BlobStateLocal = 0;
    private const int BlobStateRemote = 1;
    private const int BlobStatePendingDelete = 3;
    private const int BlobStateDeleting = 4;
    private const int StatsChunkSize = 500;
    private const int MaxCachedProjectStats = 16_384;
    private const int MaxCachedBuckets = 8_192;
    private const int MaxCachedObjects = 65_536;
    private const int MaxTrackedTombstones = 4_096;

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

    private sealed record CachedBucketState(FileBucketRecord Identity, bool ObjectsComplete, long GenHlc, string GenOrigin);

    private readonly ServerConfig _serverConfig;
    private readonly FileCatalogDb _db;
    private readonly DocumentEngine _engine;
    private readonly ObjectStoreClient _objectStore;
    private readonly StorageConfig _storageConfig;
    private readonly string _storageScope;
    private readonly PeerDiscovery? _discovery;
    private readonly PlatformEventBus _events;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FileCatalogStore> _logger;
    private readonly HybridLogicalClock _clock;
    private readonly string _nodeId;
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
    private bool _hasBucketTombstones;
    private IDisposable? _eventSubscription;
    private Action? _jobSignal;
    private Action<string, long>? _localCacheEvictHandler;
    private List<(string BlobId, string LocalPath, long SizeBytes)>? _pendingCacheFileDeletes;
    private Action<CausalBookmark>? _localCommitListener;
    private Action? _remoteApplyListener;
    private int _disposed;

    public FileCatalogStore(
        ServerConfig serverConfig,
        DocumentEngine engine,
        ObjectStoreClient objectStore,
        StorageConfig storageConfig,
        PlatformEventBus events,
        TimeProvider timeProvider,
        ILogger<FileCatalogStore> logger,
        PeerDiscovery? discovery = null)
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
        _storageScope = storageConfig.StorageScope;
        _discovery = discovery;
        _events = events;
        _timeProvider = timeProvider;
        _logger = logger;
        _clock = engine.Clock;
        _nodeId = serverConfig.Node;
    }

    public bool LocalWritesSealed => _engine.LocalWritesSealed;

    private FileCatalogStorageError? LocalWriteRefusal =>
        _engine.LocalWritesSealed ? new FileCatalogStorageError(DocumentEngine.LocalWritesSealedDetail) : null;

    public void SetJobSignal(Action signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        Volatile.Write(ref _jobSignal, signal);
    }

    public void SetLocalCacheEvictHandler(Action<string, long> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Volatile.Write(ref _localCacheEvictHandler, handler);
    }

    public void SetBookmarkListeners(Action<CausalBookmark>? onLocalCommit, Action? onRemoteApplied)
    {
        Volatile.Write(ref _localCommitListener, onLocalCommit);
        Volatile.Write(ref _remoteApplyListener, onRemoteApplied);
    }

    public ValueTask<CheckWatermarkOutcome> HasReachedBookmarkAsync(CausalBookmark bookmark, CancellationToken cancellationToken)
    {
        if (bookmark.Hlc <= 0)
        {
            return ValueTask.FromResult<CheckWatermarkOutcome>(true);
        }

        return _db.ReadAsync<CheckWatermarkOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    SELECT CASE
                        WHEN EXISTS (SELECT 1 FROM file_oplog WHERE origin_node = @origin AND hlc >= @hlc)
                          OR EXISTS (SELECT 1 FROM file_peer_cursors WHERE peer_node = @origin AND (last_hlc >= @hlc OR caught_up_hlc >= @hlc))
                        THEN 1
                        ELSE 0
                    END;
                    """;
                cmd.Parameters.AddWithValue("@origin", bookmark.OriginNode);
                cmd.Parameters.AddWithValue("@hlc", bookmark.Hlc);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0;
            },
            msg => new StorageFailure(msg),
            cancellationToken);
    }

    private void NotifyLocalCommit(long seq, long hlc) =>
        Volatile.Read(ref _localCommitListener)?.Invoke(new CausalBookmark(_nodeId, seq, hlc));

    private void NotifyRemoteApplied() =>
        Volatile.Read(ref _remoteApplyListener)?.Invoke();

    int IServerInitializer.Order => 5;

    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.InitializeAsync(cancellationToken);
            await SeedClockAsync(cancellationToken);
            var ensured = await EnsureCatalogIdAsync(cancellationToken);
            if (ensured is FileCatalogStorageError idFailure)
            {
                return new StartupFailed(nameof(FileCatalogStore), idFailure.Message);
            }

            Volatile.Write(ref _catalogId, ensured switch
            {
                string catalogId => catalogId,
                FileCatalogStorageError => string.Empty,
            });
            if (await AdoptBaseFormatAsync(cancellationToken) is FileCatalogStorageError adoptFailure)
            {
                return new StartupFailed(nameof(FileCatalogStore), adoptFailure.Message);
            }

            if (await OpenRoutesIfPopulatedAsync(cancellationToken) is FileCatalogStorageError routesFailure)
            {
                return new StartupFailed(nameof(FileCatalogStore), routesFailure.Message);
            }

            var migrated = await StartLegacyImportAsync(cancellationToken);
            var migrationFailure = migrated switch
            {
                bool => null,
                FileCatalogStorageError err => err.Message,
            } ?? await LoadReconcileHoldsAsync(cancellationToken) switch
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

    public async ValueTask<CatalogUnitOutcome> CheckpointAsync(
        IReadOnlyList<string>? configuredPeers,
        CancellationToken cancellationToken,
        bool truncate = false,
        IReadOnlySet<string>? trackedPeers = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        var pruned = await PruneReplicationStateAsync(configuredPeers, cancellationToken, trackedPeers);
        var pruneError = pruned switch
        {
            bool => null,
            FileCatalogStorageError err => err.Message,
        };
        if (pruneError is not null)
        {
            LogCatalogReadWarning(_logger, nameof(PruneReplicationStateAsync), pruneError);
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
                    SELECT s.bucket_count - (SELECT COUNT(*) FROM buckets b WHERE b.project_id = s.project_id AND substr(b.name, 1, 1) = '_'),
                        s.object_count - (SELECT COALESCE(SUM(b.object_count), 0) FROM buckets b WHERE b.project_id = s.project_id AND substr(b.name, 1, 1) = '_'),
                        s.total_bytes,
                        (SELECT COALESCE(SUM(b.total_bytes), 0) FROM buckets b WHERE b.project_id = s.project_id AND substr(b.name, 1, 1) = '_')
                    FROM project_storage_stats s
                    WHERE s.project_id = @projectId
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("@projectId", projectId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                var stats = await reader.ReadAsync(ct)
                    ? new ProjectFileStats(projectId, Math.Max(0, reader.GetInt64(0)), Math.Max(0, reader.GetInt64(1)), reader.GetInt64(2), reader.GetInt64(3))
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
                    var sb = new StringBuilder("SELECT s.project_id, s.bucket_count - (SELECT COUNT(*) FROM buckets b WHERE b.project_id = s.project_id AND substr(b.name, 1, 1) = '_'), s.object_count - (SELECT COALESCE(SUM(b.object_count), 0) FROM buckets b WHERE b.project_id = s.project_id AND substr(b.name, 1, 1) = '_'), s.total_bytes, (SELECT COALESCE(SUM(b.total_bytes), 0) FROM buckets b WHERE b.project_id = s.project_id AND substr(b.name, 1, 1) = '_') FROM project_storage_stats s WHERE s.project_id IN (");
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
                        found[id] = new ProjectFileStats(id, Math.Max(0, reader.GetInt64(1)), Math.Max(0, reader.GetInt64(2)), reader.GetInt64(3), reader.GetInt64(4));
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
        _db.Dispose();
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

        await _db.DisposeAsync();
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
            UsageThresholdEvent => null,
            Infrastructure.DatabaseDeletedEvent => null,
        };
        if (deletedProjectId is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _projectPurgeRequested, 1);
        NotifyJobsEnqueued();
    }

    private bool ShouldEnqueueRemoteDelete(string? originNode)
    {
        if (LocalBlobState != BlobStateRemote || _storageScope.Length == 0)
        {
            return true;
        }

        if (_discovery is null)
        {
            return true;
        }

        if (string.Equals(originNode, _nodeId, StringComparison.Ordinal))
        {
            return true;
        }

        if (originNode is { Length: > 0 }
            && _discovery.Find(originNode) is { } originPeer
            && _discovery.IsReachable(originPeer.Node))
        {
            return false;
        }

        return IsLexicographicallyLowestReachableNode();
    }

    private bool IsLexicographicallyLowestReachableNode()
    {
        if (_discovery is null)
        {
            return true;
        }

        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (_discovery.IsReachable(peer.Node)
                && string.CompareOrdinal(peer.Node, _nodeId) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask TrackPendingCacheDeleteLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string blobId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT local_path, size_bytes FROM local_cache WHERE blob_id = @blobId LIMIT 1;";
        cmd.Parameters.AddWithValue("@blobId", blobId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            _pendingCacheFileDeletes ??= [];
            _pendingCacheFileDeletes.Add((blobId, reader.GetString(0), reader.GetInt64(1)));
        }
    }

    private List<(string BlobId, string LocalPath, long SizeBytes)>? TakePendingCacheFileDeletes()
    {
        var pending = _pendingCacheFileDeletes;
        _pendingCacheFileDeletes = null;
        return pending;
    }

    private void ClearPendingCacheFileDeletes() => _pendingCacheFileDeletes = null;

    private void DeletePendingCacheFiles(List<(string BlobId, string LocalPath, long SizeBytes)>? pending)
    {
        if (pending is null || pending.Count == 0)
        {
            return;
        }

        var handler = Volatile.Read(ref _localCacheEvictHandler);
        lock (_touchLock)
        {
            for (var i = 0; i < pending.Count; i++)
            {
                _pendingTouches.Remove(pending[i].BlobId);
            }
        }

        for (var i = 0; i < pending.Count; i++)
        {
            var (_, localPath, sizeBytes) = pending[i];
            if (handler is not null)
            {
                handler(localPath, sizeBytes);
            }
            else
            {
                StorageStreams.DeleteQuietly(localPath);
            }
        }
    }

    private async ValueTask<bool> DecrementBlobAndQueueDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string blobId,
        int decrementBy,
        long nowMs,
        CancellationToken cancellationToken,
        bool enqueueRemoteDelete = true)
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

        if (remaining > 0)
        {
            return false;
        }

        await DeleteFetchJobLockedAsync(conn, tx, blobId, cancellationToken);

        if (state is BlobStatePendingDelete or BlobStateDeleting)
        {
            return false;
        }

        if (!enqueueRemoteDelete)
        {
            await TrackPendingCacheDeleteLockedAsync(conn, tx, blobId, cancellationToken);
            await using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM blobs WHERE blob_id = @blobId AND ref_count <= 0 AND NOT EXISTS (SELECT 1 FROM objects WHERE blob_id = @blobId);";
            delCmd.Parameters.AddWithValue("@blobId", blobId);
            await delCmd.ExecuteNonQueryAsync(cancellationToken);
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

    private static async ValueTask<long> AppendOpLogAsync(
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
            INSERT INTO file_oplog (hlc, origin_node, op_kind, project_id, bucket_id, object_key, blob_id, storage_key, payload_json, catalog_format)
            VALUES (@hlc, @originNode, @opKind, @projectId, @bucketId, @objectKey, @blobId, @storageKey, @payloadJson, @catalogFormat)
            RETURNING seq;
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
        cmd.Parameters.AddWithValue("@catalogFormat", CurrentCatalogFormat);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    [LoggerMessage(EventId = 4151, Level = LogLevel.Error, Message = "Failed to purge files for deleted project {ProjectId}: {Reason}")]
    private static partial void LogProjectPurgeFailed(ILogger logger, string projectId, string reason);

    [LoggerMessage(EventId = 4152, Level = LogLevel.Warning, Message = "Failed to flush pending local cache access timestamps during shutdown")]
    private static partial void LogTouchFlushFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4154, Level = LogLevel.Warning, Message = "File catalog metric query {Operation} failed: {Reason}")]
    private static partial void LogCatalogReadWarning(ILogger logger, string operation, string reason);
}
