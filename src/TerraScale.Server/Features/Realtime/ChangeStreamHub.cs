using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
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
    private int _activeSubscribers;
    private long _published;
    private long _rejected;
    private long _listenerFailures;
    private int _disposed;

    public ChangeStreamHub(DocumentEngine engine, RealtimeConfig config, TimeProvider timeProvider, ILogger<ChangeStreamHub> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _config = config;
        _timeProvider = timeProvider;
        _logger = logger;
        _localListener = engine.AddLocalCommitListener(OnCommitted);
        _remoteListener = engine.AddRemoteApplyListener(OnCommitted);
    }

    public RealtimeConfig Config => _config;

    public int ActiveSubscribers => Volatile.Read(ref _activeSubscribers);

    public int TopicCount => _topics.Count;

    public long Published => Interlocked.Read(ref _published);

    public long Rejected => Interlocked.Read(ref _rejected);

    public long ListenerFailures => Interlocked.Read(ref _listenerFailures);

    public SubscribeOutcome SubscribeCollection(string databaseKey, string collection) =>
        Subscribe(CollectionTopic(databaseKey, collection));

    public SubscribeOutcome SubscribeDatabase(string databaseKey) =>
        Subscribe(DatabaseTopic(databaseKey));

    public SubscribeOutcome SubscribeProject(string projectId) =>
        Subscribe(ProjectTopic(projectId));

    public SubscribeOutcome SubscribeSystem() =>
        Subscribe(SystemTopic());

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

    private SubscribeOutcome Subscribe(string topic)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _rejected);
            return new RealtimeCapacityExceeded(_config.MaxSubscribers, CapacityRetryAfter);
        }

        if (Interlocked.Increment(ref _activeSubscribers) > _config.MaxSubscribers)
        {
            Interlocked.Decrement(ref _activeSubscribers);
            Interlocked.Increment(ref _rejected);
            return new RealtimeCapacityExceeded(_config.MaxSubscribers, CapacityRetryAfter);
        }

        var subscription = new RealtimeSubscription(topic, _config.SubscriberBuffer, Release);
        lock (_topicLock)
        {
            _topics[topic] = _topics.TryGetValue(topic, out var existing) ? [.. existing, subscription] : [subscription];
            if (Volatile.Read(ref _disposed) != 0)
            {
                subscription.Close();
            }
        }

        LogSubscribed(_logger, ActiveSubscribers, _topics.Count);
        return subscription;
    }

    private void Release(RealtimeSubscription subscription)
    {
        lock (_topicLock)
        {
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

    private void Dispatch(CommittedOpBatch batch)
    {
        var databaseKey = batch.DatabaseKey;
        var isSystem = string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal);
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

    [LoggerMessage(EventId = 7622, Level = LogLevel.Error, Message = "Realtime dispatch failed for database {DatabaseKey}")]
    private static partial void LogDispatchFailed(ILogger logger, string databaseKey, Exception exception);
}
