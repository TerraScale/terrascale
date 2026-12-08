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

    private readonly RealtimeAdmission _admission;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ChangeStreamHub> _logger;
    private readonly ConcurrentDictionary<string, RealtimeSubscription[]> _topics = new(StringComparer.Ordinal);
    private readonly Lock _topicLock = new();
    private readonly SystemChangeScopes _systemScopes = new();
    private readonly IDisposable _localListener;
    private readonly IDisposable _remoteListener;
    private readonly Channel<CommittedDispatch> _dispatch;
    private readonly AuthCache _authCache;
    private int _activeSubscribers;
    private long _published;
    private long _rejected;
    private long _listenerFailures;
    private long _droppedBatches;
    private int _disposed;

    public ChangeStreamHub(
        DocumentEngine engine,
        RealtimeAdmission admission,
        AuthCache authCache,
        TimeProvider timeProvider,
        ILogger<ChangeStreamHub> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(admission);
        _admission = admission;
        _authCache = authCache;
        _timeProvider = timeProvider;
        _logger = logger;
        NodeId = engine.NodeId;
        _dispatch = Channel.CreateBounded<CommittedDispatch>(new BoundedChannelOptions(Math.Max(16, admission.Config.DispatchQueueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });
        _ = Task.Run(PumpAsync);
        _localListener = engine.AddLocalCommitListener(batch => OnCommitted(new CommittedDispatch(batch, false)));
        _remoteListener = engine.AddRemoteApplyListener(batch => OnCommitted(new CommittedDispatch(batch, true)));
    }

    public string NodeId { get; }

    public RealtimeAdmission Admission => _admission;

    public CancellationToken Stopping => _admission.Stopping;

    public bool IsStopping => _admission.IsStopping;

    public int DispatchQueueDepth => _dispatch.Reader.Count;

    public long DroppedBatches => Interlocked.Read(ref _droppedBatches);

    public RealtimeConfig Config => _admission.Config;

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

    public void BeginShutdown() => _admission.BeginShutdown();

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
        _dispatch.Writer.TryComplete();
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
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Reject(new RealtimeCapacityExceeded(Config.MaxSubscribers, RealtimeAdmission.CapacityRetryAfter));
        }

        var subscription = new RealtimeSubscription(topic, Config.SubscriberBuffer, identity, Release);
        return _admission.TryAcquire(identity, subscription.Terminate, subscription.RequestReauthorization) switch
        {
            RealtimeLease lease => Attach(subscription, lease),
            RealtimeCapacityExceeded rejected => Reject(rejected),
        };
    }

    private SubscribeOutcome Attach(RealtimeSubscription subscription, RealtimeLease lease)
    {
        var topic = subscription.Topic;
        lock (_topicLock)
        {
            subscription.Lease = lease;
            Interlocked.Increment(ref _activeSubscribers);
            _topics[topic] = _topics.TryGetValue(topic, out var existing) ? [.. existing, subscription] : [subscription];
            if (Volatile.Read(ref _disposed) != 0)
            {
                subscription.Close();
            }
        }

        LogSubscribed(_logger, ActiveSubscribers, _topics.Count);
        return subscription;
    }

    private SubscribeOutcome Reject(RealtimeCapacityExceeded rejected)
    {
        Interlocked.Increment(ref _rejected);
        return rejected;
    }

    private void Release(RealtimeSubscription subscription)
    {
        RealtimeLease? lease;
        lock (_topicLock)
        {
            lease = subscription.Lease;
            subscription.Lease = null;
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

        if (lease is null)
        {
            return;
        }

        lease.Dispose();
        var active = Interlocked.Decrement(ref _activeSubscribers);
        LogReleased(_logger, active, _topics.Count);
    }

    private void OnCommitted(CommittedDispatch batch)
    {
        if (_admission.ActiveSubscribers == 0)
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
        await foreach (var item in _dispatch.Reader.ReadAllAsync())
        {
            try
            {
                Dispatch(item);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _listenerFailures);
                LogDispatchFailed(_logger, item.Batch.DatabaseKey, ex);
            }
        }
    }

    private void OverflowAll()
    {
        List<RealtimeSubscription> all = [];
        lock (_topicLock)
        {
            foreach (var (_, subscribers) in _topics)
            {
                all.AddRange(subscribers);
            }
        }

        foreach (var subscription in all)
        {
            subscription.MarkOverflowed();
        }

        LogQueueOverflow(_logger, Config.DispatchQueueCapacity, all.Count);
    }

    public static string WatchKey(string collection, string documentId) => RealtimeAdmission.WatchKey(collection, documentId);

    private void Dispatch(CommittedDispatch item)
    {
        var batch = item.Batch;
        var databaseKey = batch.DatabaseKey;
        var isSystem = string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal);
        if (isSystem)
        {
            _admission.HandleSystemDeletes(batch, () => _authCache.InvalidateFor(batch, item.Remote));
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

    [LoggerMessage(EventId = 7624, Level = LogLevel.Warning, Message = "Realtime dispatch queue ({Capacity}) is full; overflowed {Subscribers} subscribers")]
    private static partial void LogQueueOverflow(ILogger logger, int capacity, int subscribers);

    [LoggerMessage(EventId = 7622, Level = LogLevel.Error, Message = "Realtime dispatch failed for database {DatabaseKey}")]
    private static partial void LogDispatchFailed(ILogger logger, string databaseKey, Exception exception);

    private readonly record struct CommittedDispatch(CommittedOpBatch Batch, bool Remote);
}
