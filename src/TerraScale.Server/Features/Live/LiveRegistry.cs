using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Features.Live;

public sealed record LiveOpenRequest(
    RealtimeSubscriberIdentity Identity,
    string ProjectId,
    string DatabaseKey,
    LivePlan Plan,
    LiveStreamOptions Options);

public readonly union LiveOpenOutcome(LiveStreamSession, RealtimeCapacityExceeded, LiveSharedCapacityExceeded, LiveDatabaseGone);

public readonly record struct LiveRetained;

public readonly record struct LiveRetentionExceeded(long Limit, string Scope);

public readonly union LiveRetainOutcome(LiveRetained, LiveRetentionExceeded);

public static class LiveRetentionScopes
{
    public const string Database = "database";

    public const string Project = "project";

    public const string Node = "node";
}

public sealed class LiveRegistry : IDisposable
{
    private readonly RealtimeAdmission _admission;
    private readonly LiveDatabasePin? _pins;
    private readonly Lock _lock = new();
    private readonly Lock _retentionLock = new();
    private readonly Dictionary<string, long> _retainedByProject = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cappedProjects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveDatabase> _databases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveStreamSession> _streams = new(StringComparer.Ordinal);
    private readonly IDisposable _localListener;
    private readonly IDisposable _remoteListener;
    private readonly IDisposable _restoredListener;
    private readonly IDisposable _deletedListener;
    private long _retainedOnNode;
    private bool _nodeCapped;
    private int _sharedQueries;
    private int _activeStreams;
    private int _capTurn;
    private int _disposed;

    public LiveRegistry(
        DocumentEngine engine,
        LiveConfig config,
        RealtimeAdmission admission,
        TimeProvider timeProvider,
        ILogger<LiveRegistry> logger,
        LiveDatabasePin? pins = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        Engine = engine;
        Config = config;
        TimeProvider = timeProvider;
        Logger = logger;
        _admission = admission;
        _pins = pins;
        Scheduler = new LiveScheduler(config.MaxConcurrentRequeries, config.TickSlice, timeProvider);
        EmptyWatermark = new LiveWatermark(0, engine.NodeId, 0, new Dictionary<string, long>(StringComparer.Ordinal) { [engine.NodeId] = 0 });
        _localListener = engine.AddLocalCommitListener(batch => OnCommitted(batch, replicated: false));
        _remoteListener = engine.AddRemoteApplyListener(batch => OnCommitted(batch, replicated: true));
        _restoredListener = engine.AddDatabaseRestoredListener(OnRestored);
        _deletedListener = engine.AddDatabaseDeletedListener(OnDeleted);
    }

    public DocumentEngine Engine { get; }

    public LiveConfig Config { get; }

    public TimeProvider TimeProvider { get; }

    public ILogger Logger { get; }

    public LiveScheduler Scheduler { get; }

    public LiveWatermark EmptyWatermark { get; }

    public bool IsWatched(string databaseKey) => _databases.ContainsKey(databaseKey);

    public int ActiveStreams => Volatile.Read(ref _activeStreams);

    public LiveOpenOutcome Open(LiveOpenRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stream = new LiveStreamSession(this, request);
        var lease = _admission.TryAcquire(request.Identity, stream.Terminate, stream.RequestReauthorization);
        return lease switch
        {
            RealtimeCapacityExceeded full => full,
            RealtimeLease acquired => Attach(stream, acquired, request),
        };
    }

    public void Detach(LiveStreamSession stream, LiveDatabase database, IReadOnlyList<LiveSharedQuery> shared)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(shared);
        Interlocked.Decrement(ref _activeStreams);
        _streams.TryRemove(new KeyValuePair<string, LiveStreamSession>(stream.Id, stream));
        lock (_lock)
        {
            if (database.Detach(stream, shared) > 0)
            {
                return;
            }

            if (_databases.TryGetValue(database.DatabaseKey, out var current) && ReferenceEquals(current, database))
            {
                _databases.TryRemove(database.DatabaseKey, out _);
            }
        }

        database.Dispose();
    }

    public void RequestWatermark(string streamId, string caller)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(caller);
        if (_streams.TryGetValue(streamId, out var stream) && string.Equals(stream.Owner, caller, StringComparison.Ordinal))
        {
            stream.RequestWatermark();
        }
    }

    public void Unpin(string projectId, string databaseKey) => _pins?.Unpin(projectId, databaseKey);

    public bool TryReserveShared(int count)
    {
        if (count <= 0)
        {
            return true;
        }

        var reserved = Interlocked.Add(ref _sharedQueries, count);
        if (reserved <= Config.MaxSharedQueriesPerNode)
        {
            return true;
        }

        Interlocked.Add(ref _sharedQueries, -count);
        return false;
    }

    public void ReleaseShared(int count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _sharedQueries, -count);
        }
    }

    public LiveRetainOutcome Retain(string projectId, long bytes)
    {
        ArgumentNullException.ThrowIfNull(projectId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        lock (_retentionLock)
        {
            var project = _retainedByProject.GetValueOrDefault(projectId);
            if (project + bytes > Config.MaxRetainedBytesPerProject)
            {
                _cappedProjects.Add(projectId);
                return new LiveRetentionExceeded(Config.MaxRetainedBytesPerProject, LiveRetentionScopes.Project);
            }

            if (_retainedOnNode + bytes > Config.MaxRetainedBytesPerNode)
            {
                _nodeCapped = true;
                return new LiveRetentionExceeded(Config.MaxRetainedBytesPerNode, LiveRetentionScopes.Node);
            }

            _retainedByProject[projectId] = project + bytes;
            _retainedOnNode += bytes;
            return new LiveRetained();
        }
    }

    public void Release(string projectId, long bytes)
    {
        ArgumentNullException.ThrowIfNull(projectId);
        if (bytes <= 0)
        {
            return;
        }

        lock (_retentionLock)
        {
            ReleaseLocked(projectId, bytes);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _localListener.Dispose();
        _remoteListener.Dispose();
        _restoredListener.Dispose();
        _deletedListener.Dispose();
        foreach (var database in _databases.Values)
        {
            database.Dispose();
        }

        _databases.Clear();
    }

    private void ReleaseLocked(string projectId, long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        _retainedOnNode -= bytes;
        var remaining = _retainedByProject.GetValueOrDefault(projectId) - bytes;
        if (remaining > 0)
        {
            _retainedByProject[projectId] = remaining;
        }
        else
        {
            _retainedByProject.Remove(projectId);
        }

        if (remaining < Config.MaxRetainedBytesPerProject && _cappedProjects.Remove(projectId))
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => state.Registry.RetryCapped(state.ProjectId, LiveRetentionScopes.Project), (Registry: this, ProjectId: (string?)projectId), preferLocal: false);
        }

        if (_nodeCapped && _retainedOnNode < Config.MaxRetainedBytesPerNode)
        {
            _nodeCapped = false;
            ThreadPool.UnsafeQueueUserWorkItem(static state => state.Registry.RetryCapped(state.ProjectId, LiveRetentionScopes.Node), (Registry: this, ProjectId: (string?)null), preferLocal: false);
        }
    }

    private void RetryCapped(string? projectId, string scope)
    {
        var databases = _databases.Values.ToArray();
        if (databases.Length == 0)
        {
            return;
        }

        var start = (int)((uint)Interlocked.Increment(ref _capTurn) % (uint)databases.Length);
        for (var i = 0; i < databases.Length; i++)
        {
            var database = databases[(start + i) % databases.Length];
            if ((projectId is null || string.Equals(database.ProjectId, projectId, StringComparison.Ordinal)) && database.RetryCapped(scope))
            {
                return;
            }
        }
    }

    private LiveOpenOutcome Attach(LiveStreamSession stream, RealtimeLease lease, LiveOpenRequest request)
    {
        LiveDatabase? database = null;
        LiveAttachOutcome attached;
        var created = false;
        var succeeded = false;
        lock (_lock)
        {
            if (_databases.TryGetValue(request.DatabaseKey, out var existing) && !existing.IsDeleted)
            {
                database = existing;
            }
            else
            {
                database = new LiveDatabase(this, request.ProjectId, request.DatabaseKey);
                _databases[request.DatabaseKey] = database;
                created = true;
            }

            attached = database.Attach(stream, request.Plan.Queries);
            succeeded = attached switch
            {
                LiveAttached => true,
                LiveSharedCapacityExceeded => false,
                LiveDatabaseGone => false,
            };
            if (!succeeded && created)
            {
                _databases.TryRemove(request.DatabaseKey, out _);
            }
        }

        if (succeeded && created)
        {
            database.Start();
        }

        return attached switch
        {
            LiveAttached ok => Bind(stream, lease, database, ok, request),
            LiveSharedCapacityExceeded full => Reject(lease, database, created, full),
            LiveDatabaseGone gone => Reject(lease, database, created, gone),
        };
    }

    private LiveStreamSession Bind(LiveStreamSession stream, RealtimeLease lease, LiveDatabase database, LiveAttached attached, LiveOpenRequest request)
    {
        var pinned = _pins?.TryPin(request.ProjectId, request.DatabaseKey) ?? false;
        Interlocked.Increment(ref _activeStreams);
        stream.Bind(lease, database, attached.Queries, attached.Seq, pinned);
        _streams[stream.Id] = stream;
        stream.Signal();
        return stream;
    }

    private static LiveOpenOutcome Reject(RealtimeLease lease, LiveDatabase database, bool created, LiveSharedCapacityExceeded full)
    {
        lease.Dispose();
        if (created)
        {
            database.Dispose();
        }

        return full;
    }

    private static LiveOpenOutcome Reject(RealtimeLease lease, LiveDatabase database, bool created, LiveDatabaseGone gone)
    {
        lease.Dispose();
        if (created)
        {
            database.Dispose();
        }

        return gone;
    }

    private void OnCommitted(CommittedOpBatch batch, bool replicated)
    {
        if (_databases.TryGetValue(batch.DatabaseKey, out var database))
        {
            database.OnCommitted(batch, replicated);
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (_databases.TryGetValue(restored.DatabaseKey, out var database))
        {
            database.OnRestored(restored);
        }
    }

    private void OnDeleted(DatabaseDeletedEvent deleted)
    {
        if (_databases.TryGetValue(deleted.DatabaseKey, out var database))
        {
            database.OnDeleted();
        }
    }
}
