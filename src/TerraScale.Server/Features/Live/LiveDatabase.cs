using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Live;

public sealed record LiveView(IReadOnlyList<LiveQueryState?> States, IReadOnlyList<LiveWatermark?> Through, IReadOnlyList<long> Fresh, IReadOnlyList<long> Changed, bool Split, bool Settled, bool EpochCurrent = true);

public readonly record struct LiveSharedCapacityExceeded(int Limit, string Scope);

public readonly record struct LiveDatabaseGone;

public sealed record LiveAttached(IReadOnlyList<LiveSharedQuery> Queries, long Seq);

public readonly union LiveAttachOutcome(LiveAttached, LiveSharedCapacityExceeded, LiveDatabaseGone);

public sealed partial class LiveDatabase : IDisposable
{
    private readonly LiveRegistry _registry;
    private readonly DocumentEngine _engine;
    private readonly LiveConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LiveSharedQuery> _queries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LiveSharedQuery>> _byCollection = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LiveSharedQuery>> _byReplicatedCollection = new(StringComparer.Ordinal);
    private readonly Dictionary<LiveSharedQuery, List<LiveStreamSession>> _subscribers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<LiveStreamSession> _streams = new(ReferenceEqualityComparer.Instance);
    private HashSet<LiveStreamSession> _prompt = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<LiveStreamSession> _opening = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LiveStreamSession, long> _awaiting = new(ReferenceEqualityComparer.Instance);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private LiveWatermark? _watermark;
    private TaskCompletionSource? _seqWaiter;
    private long _seqTarget;
    private long _notifiedSeq;
    private long _restoreGen;
    private long _retainedBytes;
    private bool _databaseCapped;
    private int _dirty;
    private long _dirtyOrder;
    private long _broadcastSeq;
    private bool _dependenciesStale;
    private bool _deleted;
    private int _disposed;

    public LiveDatabase(LiveRegistry registry, string projectId, string databaseKey)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(projectId);
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        ProjectId = projectId;
        _registry = registry;
        _engine = registry.Engine;
        _config = registry.Config;
        _timeProvider = registry.TimeProvider;
        _logger = registry.Logger;
        DatabaseKey = databaseKey;
    }

    public string ProjectId { get; }

    public string DatabaseKey { get; }

    public bool IsDeleted
    {
        get
        {
            lock (_lock)
            {
                return _deleted;
            }
        }
    }

    public void Start() => _loop = Task.Run(() => RunAsync(_stop.Token));

    public LiveAttachOutcome Attach(LiveStreamSession stream, IReadOnlyList<LivePlannedQuery> plan)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(plan);
        var keys = new string[plan.Count];
        for (var i = 0; i < plan.Count; i++)
        {
            keys[i] = LiveCanonical.QuerySpecKey(plan[i].Spec);
        }

        var attached = new LiveSharedQuery[plan.Count];
        long seq;
        lock (_lock)
        {
            if (_deleted)
            {
                return new LiveDatabaseGone();
            }

            var fresh = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < keys.Length; i++)
            {
                if (!_queries.ContainsKey(keys[i]))
                {
                    fresh.Add(keys[i]);
                }
            }

            if (_queries.Count + fresh.Count > _config.MaxSharedQueriesPerDatabase)
            {
                return new LiveSharedCapacityExceeded(_config.MaxSharedQueriesPerDatabase, "database");
            }

            if (!_registry.TryReserveShared(fresh.Count))
            {
                return new LiveSharedCapacityExceeded(_config.MaxSharedQueriesPerNode, "node");
            }

            for (var i = 0; i < keys.Length; i++)
            {
                if (!_queries.TryGetValue(keys[i], out var shared))
                {
                    shared = new LiveSharedQuery(keys[i], plan[i].Spec);
                    _queries[keys[i]] = shared;
                    _subscribers[shared] = [];
                    Index(shared);
                    MarkDirty(shared);
                }

                _subscribers[shared].Add(stream);
                shared.Subscribers++;
                attached[i] = shared;
            }

            _streams.Add(stream);
            _opening.Add(stream);
            seq = _notifiedSeq;
        }

        Wake();
        return new LiveAttached(attached, seq);
    }

    public int Detach(LiveStreamSession stream, IReadOnlyList<LiveSharedQuery> shared)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(shared);
        var released = 0;
        int remaining;
        lock (_lock)
        {
            _streams.Remove(stream);
            _prompt.Remove(stream);
            _awaiting.Remove(stream);
            _opening.Remove(stream);
            for (var i = 0; i < shared.Count; i++)
            {
                var query = shared[i];
                if (!_subscribers.TryGetValue(query, out var subscribers) || !subscribers.Remove(stream))
                {
                    continue;
                }

                query.Subscribers--;
                if (query.Subscribers > 0)
                {
                    continue;
                }

                if (_queries.TryGetValue(query.Key, out var current) && ReferenceEquals(current, query))
                {
                    _queries.Remove(query.Key);
                }

                _subscribers.Remove(query);
                Unindex(query);
                ClearDirty(query);
                Unretain(query.RetainedBytes);
                released++;
            }

            remaining = _streams.Count;
        }

        _registry.ReleaseShared(released);
        return remaining;
    }

    public LiveView Read(LiveStreamSession stream, long? openedAt)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var shared = stream.Shared;
        var fresh = new long[shared.Count];
        var changed = new long[shared.Count];
        bool split;
        var states = new LiveQueryState?[shared.Count];
        var through = new LiveWatermark?[shared.Count];
        var settled = true;
        var epochCurrent = true;
        lock (_lock)
        {
            for (var i = 0; i < shared.Count; i++)
            {
                var query = shared[i];
                states[i] = query.Latest;
                through[i] = query.CurrentThrough;
                if (_epoch >= 0 && query.CurrentThrough is { } cut && cut.RestoreEpoch != _epoch)
                {
                    epochCurrent = false;
                }

                if (openedAt is { } seq && query.Dirty && query.MinDirtySeq <= seq && !Heavy(query) && !query.Failing && query.Latest is { Outcome: LiveQuerySnapshot })
                {
                    settled = false;
                }
            }

            split = Spread(shared, fresh, changed);
            stream.Holding = epochCurrent && !split && Holds(fresh, changed);
        }

        return new LiveView(states, through, fresh, changed, split, settled, epochCurrent);
    }

    public void Opened(LiveStreamSession stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_lock)
        {
            _opening.Remove(stream);
        }
    }

    public void RequestWatermark(LiveStreamSession stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        bool current;
        lock (_lock)
        {
            if (_deleted || !_streams.Contains(stream))
            {
                return;
            }

            current = _broadcastSeq >= 0 && Covered(stream, _notifiedSeq);
            if (!current)
            {
                _awaiting[stream] = _notifiedSeq;
                _prompt.Add(stream);
            }
        }

        if (current)
        {
            stream.Signal();
        }
        else
        {
            Wake();
        }
    }

    public void OnCommitted(CommittedOpBatch batch, bool replicated)
    {
        var entries = batch.Entries;
        var index = replicated ? _byReplicatedCollection : _byCollection;
        bool wake;
        lock (_lock)
        {
            if (_deleted)
            {
                return;
            }

            var dirtyBefore = _dirty;
            var pendingBefore = _notifiedSeq > _broadcastSeq;
            var maxSeq = _notifiedSeq;
            var schemaChanged = false;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.Seq > maxSeq)
                {
                    maxSeq = entry.Seq;
                }

                if (IsSchemaChange(entry.Kind))
                {
                    schemaChanged = true;
                }
                else if (index.TryGetValue(entry.Collection, out var affected))
                {
                    for (var j = 0; j < affected.Count; j++)
                    {
                        MarkDirty(affected[j], entry.Seq);
                    }
                }
            }

            if (schemaChanged)
            {
                _dependenciesStale = true;
                MarkAllDirty(maxSeq, force: true);
            }

            _notifiedSeq = maxSeq;
            ReleaseSeqWaiter();
            wake = schemaChanged || _dirty != dirtyBefore || !pendingBefore;
        }

        if (wake)
        {
            Wake();
        }
    }

    public void OnRestored(DatabaseRestoredEvent restored)
    {
        lock (_lock)
        {
            if (_deleted)
            {
                return;
            }

            Invalidate(restored.RestoreEpoch, restored.LastSeq);
        }

        Wake();
    }

    public void OnDeleted()
    {
        LiveStreamSession[] streams;
        lock (_lock)
        {
            if (_deleted)
            {
                return;
            }

            _deleted = true;
            streams = [.. _streams];
            _seqWaiter?.TrySetResult();
            _seqWaiter = null;
        }

        foreach (var stream in streams)
        {
            stream.Terminate(LiveEvents.Closed, LiveReasons.DatabaseDeleted);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _wake.Writer.TryComplete();
        lock (_lock)
        {
            _seqWaiter?.TrySetResult();
            _seqWaiter = null;
        }

        _ = _loop.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), _stop, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static bool IsSchemaChange(string kind) =>
        string.Equals(kind, OpLogKinds.CollectionCreate, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.CollectionDrop, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.CollectionAddField, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.CollectionDropField, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.CollectionAddRelation, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.CollectionDropRelation, StringComparison.Ordinal);

    private void Wake() => _wake.Writer.TryWrite(true);

    private void MarkDirty(LiveSharedQuery query, long seq = 0, bool force = false)
    {
        if (!force && query.StickyFailure)
        {
            return;
        }

        if (force)
        {
            query.RetryAt = 0;
            query.Backoff = TimeSpan.Zero;
        }

        if (seq > query.DirtySeq)
        {
            query.DirtySeq = seq;
        }

        if (!query.Dirty)
        {
            query.Dirty = true;
            query.MinDirtySeq = seq;
            query.DirtyOrder = ++_dirtyOrder;
            _dirty++;
        }
        else if (seq < query.MinDirtySeq)
        {
            query.MinDirtySeq = seq;
        }
    }

    private void ClearDirty(LiveSharedQuery query)
    {
        if (query.Dirty)
        {
            query.Dirty = false;
            query.DirtySeq = 0;
            query.MinDirtySeq = 0;
            _dirty--;
        }
    }

    private void MarkAllDirty(long seq = 0, bool force = false)
    {
        foreach (var query in _queries.Values)
        {
            MarkDirty(query, seq, force);
        }
    }

    private void ReleaseSeqWaiter()
    {
        if (_seqWaiter is { } waiter && _notifiedSeq >= _seqTarget)
        {
            _seqWaiter = null;
            waiter.TrySetResult();
        }
    }

    private void Index(LiveSharedQuery query)
    {
        Index(_byCollection, query.Dependencies, query);
        Index(_byReplicatedCollection, query.ReplicatedDependencies, query);
    }

    private static void Index(Dictionary<string, List<LiveSharedQuery>> index, HashSet<string> collections, LiveSharedQuery query)
    {
        foreach (var collection in collections)
        {
            if (!index.TryGetValue(collection, out var list))
            {
                list = [];
                index[collection] = list;
            }

            list.Add(query);
        }
    }

    private void Unindex(LiveSharedQuery query)
    {
        Unindex(_byCollection, query.Dependencies, query);
        Unindex(_byReplicatedCollection, query.ReplicatedDependencies, query);
    }

    private static void Unindex(Dictionary<string, List<LiveSharedQuery>> index, HashSet<string> collections, LiveSharedQuery query)
    {
        foreach (var collection in collections)
        {
            if (index.TryGetValue(collection, out var list) && list.Remove(query) && list.Count == 0)
            {
                index.Remove(collection);
            }
        }
    }

    private void Reindex(LiveSharedQuery query, HashSet<string> dependencies, HashSet<string> replicatedDependencies)
    {
        Unindex(query);
        dependencies.Add(query.Spec.Collection);
        replicatedDependencies.Add(query.Spec.Collection);
        replicatedDependencies.UnionWith(dependencies);
        if (query.Latest is { Outcome: LiveQuerySnapshot }
            && (!dependencies.IsSubsetOf(query.Dependencies) || !replicatedDependencies.IsSubsetOf(query.ReplicatedDependencies)))
        {
            MarkDirty(query);
        }

        query.Dependencies = dependencies;
        query.ReplicatedDependencies = replicatedDependencies;
        query.DependenciesResolved = true;
        Index(query);
    }

    private static bool Older(LiveWatermark candidate, LiveWatermark than) => LiveWire.Older(candidate, than);

    private bool Store(LiveSharedQuery query, LiveQueryItemOutcome outcome)
    {
        if (query.Matches(outcome))
        {
            return false;
        }

        var (rows, bytes) = LiveSharedQuery.Measure(outcome);
        if (rows > _config.MaxMaterializedRowsPerStream || bytes > _config.MaxRetainedBytesPerStream)
        {
            return Replace(query, new LiveQueryError(
                LiveErrorCodes.LimitExceeded,
                $"This live query's result exceeds {_config.MaxMaterializedRowsPerStream} rows or {_config.MaxRetainedBytesPerStream} bytes; it is retried with backoff. Narrow the query.",
                Retryable: true), null);
        }

        var growth = bytes - query.RetainedBytes;
        if (growth <= 0)
        {
            Unretain(-growth);
            return Retained(query, outcome, rows, bytes, 0);
        }

        if (_retainedBytes + growth > _config.MaxRetainedBytesPerDatabase)
        {
            _databaseCapped = true;
            return Replace(query, RetentionExceeded(_config.MaxRetainedBytesPerDatabase, LiveRetentionScopes.Database), LiveRetentionScopes.Database);
        }

        return _registry.Retain(ProjectId, growth) switch
        {
            LiveRetained => Retained(query, outcome, rows, bytes, growth),
            LiveRetentionExceeded exceeded => Replace(query, RetentionExceeded(exceeded.Limit, exceeded.Scope), exceeded.Scope),
        };
    }

    private bool Retained(LiveSharedQuery query, LiveQueryItemOutcome outcome, int rows, long bytes, long growth)
    {
        _retainedBytes += growth;
        query.CapScope = null;
        query.Replace(outcome, rows, bytes);
        return true;
    }

    private bool Replace(LiveSharedQuery query, LiveQueryError error, string? capScope)
    {
        query.CapScope = capScope;
        if (query.Matches(error))
        {
            return false;
        }

        Unretain(query.RetainedBytes);
        query.Replace(error, 0, 0);
        return true;
    }

    private void Unretain(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        _retainedBytes -= bytes;
        _registry.Release(ProjectId, bytes);
        if (_databaseCapped && _retainedBytes < _config.MaxRetainedBytesPerDatabase)
        {
            _databaseCapped = false;
            RetryCappedLocked(LiveRetentionScopes.Database);
        }
    }

    public bool RetryCapped(string scope)
    {
        lock (_lock)
        {
            return !_deleted && RetryCappedLocked(scope);
        }
    }

    private bool RetryCappedLocked(string scope)
    {
        LiveSharedQuery? next = null;
        foreach (var query in _queries.Values)
        {
            if (string.Equals(query.CapScope, scope, StringComparison.Ordinal) && (next is null || query.RetryAt < next.RetryAt))
            {
                next = query;
            }
        }

        if (next is null)
        {
            return false;
        }

        next.RetryAt = 0;
        MarkDirty(next);
        Wake();
        return true;
    }

    private static LiveQueryError RetentionExceeded(long limit, string scope) => new(
        LiveErrorCodes.LimitExceeded,
        $"Live results retained for this {scope} exceed {limit} bytes; it is retried when capacity frees. Close other live queries or narrow this one.",
        Retryable: true);

    private HashSet<LiveStreamSession> SubscribersOf(LiveSharedQuery query, HashSet<LiveStreamSession>? notify)
    {
        notify ??= new HashSet<LiveStreamSession>(ReferenceEqualityComparer.Instance);
        if (_subscribers.TryGetValue(query, out var streams))
        {
            notify.UnionWith(streams);
        }

        return notify;
    }

    [LoggerMessage(EventId = 7800, Level = LogLevel.Warning, Message = "Live evaluation failed for database {DatabaseKey}: {Detail}")]
    private static partial void LogBatchFailure(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7801, Level = LogLevel.Error, Message = "Live evaluation crashed for database {DatabaseKey}")]
    private static partial void LogBatchCrash(ILogger logger, string databaseKey, Exception exception);
}
