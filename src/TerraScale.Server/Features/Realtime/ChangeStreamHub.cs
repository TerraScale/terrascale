using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed partial class ChangeStreamHub : IDisposable
{
    private const char TopicSeparator = '\u001f';

    private static readonly TimeSpan CapacityRetryAfter = TimeSpan.FromSeconds(5);

    private readonly RealtimeConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ChangeStreamHub> _logger;
    private readonly ConcurrentDictionary<string, RealtimeSubscription[]> _topics = new(StringComparer.Ordinal);
    private readonly Lock _topicLock = new();
    private readonly SystemChangeScopes _systemScopes = new();
    private readonly IDisposable _localListener;
    private readonly IDisposable _remoteListener;
    private readonly Dictionary<string, int> _projectCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _callerCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RealtimeSubscription>> _watchers = new(StringComparer.Ordinal);
    private readonly HashSet<RealtimeSubscription> _userSessions = [];
    private readonly HashSet<RealtimeSubscription> _all = [];
    private readonly Channel<CommittedOpBatch> _dispatch;
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenRegistration _lifetimeRegistration;
    private int _activeSubscribers;
    private long _published;
    private long _rejected;
    private long _listenerFailures;
    private long _droppedBatches;
    private int _disposed;

    public ChangeStreamHub(
        DocumentEngine engine,
        RealtimeConfig config,
        TimeProvider timeProvider,
        ILogger<ChangeStreamHub> logger,
        IHostApplicationLifetime? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _config = config;
        _timeProvider = timeProvider;
        _logger = logger;
        NodeId = engine.NodeId;
        _dispatch = Channel.CreateBounded<CommittedOpBatch>(new BoundedChannelOptions(Math.Max(16, config.DispatchQueueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });
        _ = Task.Run(PumpAsync);
        _localListener = engine.AddLocalCommitListener(OnCommitted);
        _remoteListener = engine.AddRemoteApplyListener(OnCommitted);
        if (lifetime is not null)
        {
            _lifetimeRegistration = lifetime.ApplicationStopping.Register(static state => ((ChangeStreamHub)state!).BeginShutdown(), this);
        }
    }

    public string NodeId { get; }

    public CancellationToken Stopping => _stopping.Token;

    public bool IsStopping => _stopping.IsCancellationRequested;

    public int DispatchQueueDepth => _dispatch.Reader.Count;

    public long DroppedBatches => Interlocked.Read(ref _droppedBatches);

    public RealtimeConfig Config => _config;

    public int ActiveSubscribers => Volatile.Read(ref _activeSubscribers);

    public int TopicCount => _topics.Count;

    public long Published => Interlocked.Read(ref _published);

    public long Rejected => Interlocked.Read(ref _rejected);

    public long ListenerFailures => Interlocked.Read(ref _listenerFailures);

    public SubscribeOutcome SubscribeCollection(string databaseKey, string collection, RealtimeSubscriberIdentity identity) =>
        Subscribe(CollectionTopic(databaseKey, collection), identity);

    public SubscribeOutcome SubscribeDatabase(string databaseKey, RealtimeSubscriberIdentity identity) =>
        Subscribe(DatabaseTopic(databaseKey), identity);

    public SubscribeOutcome SubscribeProject(string projectId) =>
        Subscribe(ProjectTopic(projectId), RealtimeSubscriberIdentity.DashboardFeed);

    public SubscribeOutcome SubscribeProject(string projectId, RealtimeSubscriberIdentity identity) =>
        Subscribe(ProjectTopic(projectId), identity);

    public SubscribeOutcome SubscribeSystem() =>
        Subscribe(SystemTopic(), RealtimeSubscriberIdentity.DashboardFeed);

    public void BeginShutdown()
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        _stopping.Cancel();
        RealtimeSubscription[] all;
        lock (_topicLock)
        {
            all = [.. _all];
        }

        foreach (var subscription in all)
        {
            subscription.Terminate(RealtimeEventTypes.Shutdown, "server_shutting_down");
        }

        LogShutdown(_logger, all.Length);
    }

    public static string? MapEventType(string kind)
    {
        if (string.Equals(kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal))
        {
            return RealtimeEventTypes.Insert;
        }

        if (string.Equals(kind, OpLogKinds.DocumentUpdate, StringComparison.Ordinal)
            || string.Equals(kind, OpLogKinds.DocumentUpsert, StringComparison.Ordinal))
        {
            return RealtimeEventTypes.Update;
        }

        return string.Equals(kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal) ? RealtimeEventTypes.Delete : null;
    }

    public static string? ProjectIdOf(string databaseKey)
    {
        if (!databaseKey.StartsWith("p_", StringComparison.Ordinal))
        {
            return null;
        }

        var end = databaseKey.IndexOf('_', 2);
        return end > 2 ? databaseKey[2..end] : null;
    }

    public static string DatabaseNameOf(string databaseKey)
    {
        if (ProjectIdOf(databaseKey) is not { } projectId)
        {
            return databaseKey;
        }

        return databaseKey[(projectId.Length + 3)..];
    }

    public RealtimeChangePayload? ToPayload(string databaseKey, OpLogEntry entry, bool includeDocument)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (MapEventType(entry.Kind) is not { } eventType || entry.DocId is not { Length: > 0 } documentId)
        {
            return null;
        }

        var document = includeDocument && !string.Equals(eventType, RealtimeEventTypes.Delete, StringComparison.Ordinal)
            ? ParseDocument(entry.Payload)
            : null;
        return new RealtimeChangePayload(
            entry.Seq,
            entry.Hlc,
            entry.OpId,
            entry.OriginNode,
            eventType,
            DatabaseNameOf(databaseKey),
            entry.Collection,
            documentId,
            document,
            ParseTimestamp(entry.CreatedAt));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _localListener.Dispose();
        _remoteListener.Dispose();
        _lifetimeRegistration.Dispose();
        _dispatch.Writer.TryComplete();
        _stopping.Cancel();
        lock (_topicLock)
        {
            foreach (var (_, subscribers) in _topics)
            {
                foreach (var subscriber in subscribers)
                {
                    subscriber.Close();
                }
            }
        }
    }

    private SubscribeOutcome Subscribe(string topic, RealtimeSubscriberIdentity identity)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stopping.IsCancellationRequested)
        {
            Interlocked.Increment(ref _rejected);
            return new RealtimeCapacityExceeded(_config.MaxSubscribers, CapacityRetryAfter);
        }

        RealtimeSubscription subscription;
        lock (_topicLock)
        {
            var limit = identity.Dashboard ? _config.MaxSubscribers : _config.MaxSubscribers - _config.DashboardReserve;
            if (_activeSubscribers >= limit)
            {
                return Reject(_config.MaxSubscribers, "node");
            }

            if (identity.ProjectId is { } projectId && _projectCounts.GetValueOrDefault(projectId) >= _config.MaxPerProject)
            {
                return Reject(_config.MaxPerProject, "project");
            }

            if (identity.Caller is { } caller && _callerCounts.GetValueOrDefault(caller) >= _config.MaxPerCaller)
            {
                return Reject(_config.MaxPerCaller, "caller");
            }

            subscription = new RealtimeSubscription(topic, _config.SubscriberBuffer, identity, Release);
            Interlocked.Increment(ref _activeSubscribers);
            Track(subscription);
            _topics[topic] = _topics.TryGetValue(topic, out var existing) ? [.. existing, subscription] : [subscription];
            if (Volatile.Read(ref _disposed) != 0)
            {
                subscription.Close();
            }
        }

        LogSubscribed(_logger, ActiveSubscribers, _topics.Count);
        return subscription;
    }

    private RealtimeCapacityExceeded Reject(int limit, string scope)
    {
        Interlocked.Increment(ref _rejected);
        return new RealtimeCapacityExceeded(limit, CapacityRetryAfter) { Scope = scope };
    }

    private void Track(RealtimeSubscription subscription)
    {
        var identity = subscription.Identity;
        _all.Add(subscription);
        if (identity.ProjectId is { } projectId)
        {
            _projectCounts[projectId] = _projectCounts.GetValueOrDefault(projectId) + 1;
        }

        if (identity.Caller is { } caller)
        {
            _callerCounts[caller] = _callerCounts.GetValueOrDefault(caller) + 1;
        }

        if (identity.UserSession)
        {
            _userSessions.Add(subscription);
        }

        foreach (var key in identity.WatchKeys)
        {
            if (!_watchers.TryGetValue(key, out var list))
            {
                list = [];
                _watchers[key] = list;
            }

            list.Add(subscription);
        }
    }

    private void Untrack(RealtimeSubscription subscription)
    {
        var identity = subscription.Identity;
        _all.Remove(subscription);
        _userSessions.Remove(subscription);
        Decrement(_projectCounts, identity.ProjectId);
        Decrement(_callerCounts, identity.Caller);
        foreach (var key in identity.WatchKeys)
        {
            if (_watchers.TryGetValue(key, out var list) && list.Remove(subscription) && list.Count == 0)
            {
                _watchers.Remove(key);
            }
        }
    }

    private static void Decrement(Dictionary<string, int> counts, string? key)
    {
        if (key is null || !counts.TryGetValue(key, out var current))
        {
            return;
        }

        if (current <= 1)
        {
            counts.Remove(key);
        }
        else
        {
            counts[key] = current - 1;
        }
    }

    private void Release(RealtimeSubscription subscription)
    {
        lock (_topicLock)
        {
            Untrack(subscription);
            if (_topics.TryGetValue(subscription.Topic, out var existing))
            {
                var index = Array.IndexOf(existing, subscription);
                if (index >= 0)
                {
                    if (existing.Length == 1)
                    {
                        _topics.TryRemove(subscription.Topic, out _);
                    }
                    else
                    {
                        _topics[subscription.Topic] = [.. existing[..index], .. existing[(index + 1)..]];
                    }
                }
            }
        }

        var active = Interlocked.Decrement(ref _activeSubscribers);
        LogReleased(_logger, active, _topics.Count);
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (Volatile.Read(ref _activeSubscribers) == 0)
        {
            return;
        }

        if (!_dispatch.Writer.TryWrite(batch) && Volatile.Read(ref _disposed) == 0)
        {
            Interlocked.Increment(ref _droppedBatches);
            OverflowAll();
        }
    }

    private async Task PumpAsync()
    {
        await foreach (var batch in _dispatch.Reader.ReadAllAsync())
        {
            try
            {
                Dispatch(batch);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _listenerFailures);
                LogDispatchFailed(_logger, batch.DatabaseKey, ex);
            }
        }
    }

    private void OverflowAll()
    {
        RealtimeSubscription[] all;
        lock (_topicLock)
        {
            all = [.. _all];
        }

        foreach (var subscription in all)
        {
            subscription.MarkOverflowed();
        }

        LogQueueOverflow(_logger, _config.DispatchQueueCapacity, all.Length);
    }

    private void HandleSystemDeletes(CommittedOpBatch batch)
    {
        foreach (var entry in batch.Entries)
        {
            if (!string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal) || entry.DocId is not { Length: > 0 } docId)
            {
                continue;
            }

            (string? EventType, string? Reason) action = entry.Collection switch
            {
                "api_keys" => (RealtimeEventTypes.Revoked, "api_key_revoked"),
                "projects" => (RealtimeEventTypes.Closed, "project_deleted"),
                "databases" => (RealtimeEventTypes.Closed, "database_deleted"),
                "sessions" => (string.Empty, string.Empty),
                _ => (null, null),
            };
            var eventType = action.EventType;
            var reason = action.Reason;
            if (eventType is null || reason is null)
            {
                continue;
            }

            RealtimeSubscription[] affected;
            lock (_topicLock)
            {
                affected = eventType.Length == 0
                    ? [.. _userSessions]
                    : _watchers.TryGetValue(WatchKey(entry.Collection, docId), out var list) ? [.. list] : [];
            }

            foreach (var subscription in affected)
            {
                if (eventType.Length == 0)
                {
                    subscription.RequestReauthorization();
                }
                else
                {
                    subscription.Terminate(eventType, reason);
                }
            }
        }
    }

    public static string WatchKey(string collection, string documentId) =>
        string.Concat(collection, TopicSeparator.ToString(), documentId);

    private void Dispatch(CommittedOpBatch batch)
    {
        var databaseKey = batch.DatabaseKey;
        var isSystem = string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal);
        if (isSystem)
        {
            HandleSystemDeletes(batch);
        }

        var databaseSubscribers = isSystem ? null : Lookup(DatabaseTopic(databaseKey));
        var projectSubscribers = isSystem || ProjectIdOf(databaseKey) is not { } projectId ? null : Lookup(ProjectTopic(projectId));
        var systemSubscribers = isSystem ? Lookup(SystemTopic()) : null;
        foreach (var entry in batch.Entries)
        {
            if (MapEventType(entry.Kind) is null)
            {
                continue;
            }

            var collectionSubscribers = isSystem ? null : Lookup(CollectionTopic(databaseKey, entry.Collection));
            if (collectionSubscribers is null && databaseSubscribers is null && projectSubscribers is null && systemSubscribers is null)
            {
                continue;
            }

            if (ToPayload(databaseKey, entry, includeDocument: !isSystem) is not { } payload)
            {
                continue;
            }

            if (isSystem)
            {
                payload = payload with { SystemScope = _systemScopes.Resolve(payload.Collection, payload.DocumentId, payload.EventType, entry.Payload) };
            }

            Publish(collectionSubscribers, payload);
            Publish(databaseSubscribers, payload);
            Publish(projectSubscribers, payload);
            Publish(systemSubscribers, payload);
        }
    }

    private void Publish(RealtimeSubscription[]? subscribers, RealtimeChangePayload payload)
    {
        if (subscribers is null)
        {
            return;
        }

        for (var i = 0; i < subscribers.Length; i++)
        {
            subscribers[i].Publish(payload);
            Interlocked.Increment(ref _published);
        }
    }

    private RealtimeSubscription[]? Lookup(string topic) =>
        _topics.TryGetValue(topic, out var subscribers) && subscribers.Length > 0 ? subscribers : null;

    private DateTimeOffset ParseTimestamp(string createdAt) =>
        DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : _timeProvider.GetUtcNow();

    private static JsonElement? ParseDocument(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                ? data.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string CollectionTopic(string databaseKey, string collection) =>
        string.Concat("c", TopicSeparator.ToString(), databaseKey, TopicSeparator.ToString(), collection);

    private static string DatabaseTopic(string databaseKey) =>
        string.Concat("d", TopicSeparator.ToString(), databaseKey);

    private static string ProjectTopic(string projectId) =>
        string.Concat("p", TopicSeparator.ToString(), projectId);

    private static string SystemTopic() => "s";

    [LoggerMessage(EventId = 7620, Level = LogLevel.Debug, Message = "Realtime subscriber opened: {Active} active subscribers across {Topics} topics")]
    private static partial void LogSubscribed(ILogger logger, int active, int topics);

    [LoggerMessage(EventId = 7621, Level = LogLevel.Debug, Message = "Realtime subscriber closed: {Active} active subscribers across {Topics} topics")]
    private static partial void LogReleased(ILogger logger, int active, int topics);

    [LoggerMessage(EventId = 7623, Level = LogLevel.Information, Message = "Realtime hub shutting down; notified {Subscribers} subscribers")]
    private static partial void LogShutdown(ILogger logger, int subscribers);

    [LoggerMessage(EventId = 7624, Level = LogLevel.Warning, Message = "Realtime dispatch queue ({Capacity}) is full; overflowed {Subscribers} subscribers")]
    private static partial void LogQueueOverflow(ILogger logger, int capacity, int subscribers);

    [LoggerMessage(EventId = 7622, Level = LogLevel.Error, Message = "Realtime dispatch failed for database {DatabaseKey}")]
    private static partial void LogDispatchFailed(ILogger logger, string databaseKey, Exception exception);
}
