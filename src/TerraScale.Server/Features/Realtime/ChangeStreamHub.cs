using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed partial class ChangeStreamHub : IDisposable
{
    private const string CollectionTopicPrefix = "c\u001f";
    private const string DatabaseTopicPrefix = "d\u001f";
    private const string ProjectTopicPrefix = "p\u001f";
    private const string TopicSeparatorText = "\u001f";
    private const int MaxRetainedBufferBytes = 64 * 1024;

    private static readonly RealtimeTopicKey SystemTopicKey = new(RealtimeTopicScope.System, string.Empty, string.Empty);

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _tlsSerializeBuffer;

    private readonly RealtimeAdmission _admission;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ChangeStreamHub> _logger;
    private readonly ConcurrentDictionary<RealtimeTopicKey, RealtimeSubscription[]> _topics = new();
    private readonly Lock _topicLock = new();
    private readonly IDisposable _localListener;
    private readonly IDisposable _remoteListener;
    private readonly IDisposable _restoredListener;
    private readonly Channel<CommittedDispatch> _systemChanges;
    private readonly AuthCache _authCache;
    private int _activeSubscribers;
    private int _collectionSubscribers;
    private int _databaseSubscribers;
    private int _projectSubscribers;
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
        _systemChanges = Channel.CreateBounded<CommittedDispatch>(new BoundedChannelOptions(Math.Max(16, admission.Config.DispatchQueueCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
        _ = Task.Run(DispatchSystemChangesAsync);
        _localListener = engine.AddLocalCommitListener(batch => OnCommitted(new CommittedDispatch(batch, false)));
        _remoteListener = engine.AddRemoteApplyListener(batch => OnCommitted(new CommittedDispatch(batch, true)));
        _restoredListener = engine.AddDatabaseRestoredListener(OnRestored);
    }

    public string NodeId { get; }

    public RealtimeAdmission Admission => _admission;

    public CancellationToken Stopping => _admission.Stopping;

    public bool IsStopping => _admission.IsStopping;

    public int DispatchQueueDepth => _systemChanges.Reader.Count;

    public long DroppedBatches => Interlocked.Read(ref _droppedBatches);

    public RealtimeConfig Config => _admission.Config;

    public int ActiveSubscribers => Volatile.Read(ref _activeSubscribers);

    public int TopicCount => _topics.Count;

    public long Published => Interlocked.Read(ref _published);

    public long Rejected => Interlocked.Read(ref _rejected);

    public long ListenerFailures => Interlocked.Read(ref _listenerFailures);

    public SubscribeOutcome SubscribeCollection(string databaseKey, string collection, RealtimeSubscriberIdentity identity) =>
        Subscribe(CollectionTopic(databaseKey, collection), new RealtimeTopicKey(RealtimeTopicScope.Collection, databaseKey, collection), identity);

    public SubscribeOutcome SubscribeDatabase(string databaseKey, RealtimeSubscriberIdentity identity) =>
        Subscribe(DatabaseTopic(databaseKey), new RealtimeTopicKey(RealtimeTopicScope.Database, databaseKey, string.Empty), identity);

    public SubscribeOutcome SubscribeProject(string projectId) =>
        Subscribe(ProjectTopic(projectId), new RealtimeTopicKey(RealtimeTopicScope.Project, projectId, string.Empty), RealtimeSubscriberIdentity.DashboardFeed);

    public SubscribeOutcome SubscribeProject(string projectId, RealtimeSubscriberIdentity identity) =>
        Subscribe(ProjectTopic(projectId), new RealtimeTopicKey(RealtimeTopicScope.Project, projectId, string.Empty), identity);

    public SubscribeOutcome SubscribeSystem() =>
        Subscribe(SystemTopic(), SystemTopicKey, RealtimeSubscriberIdentity.DashboardFeed);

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

    private static string? ProjectWideIdOf(string databaseKey) =>
        Features.Databases.TenantAccess.IsTenantHandle(DatabaseNameOf(databaseKey)) ? null : ProjectIdOf(databaseKey);

    public static string DatabaseNameOf(string databaseKey)
    {
        if (!databaseKey.StartsWith("p_", StringComparison.Ordinal))
        {
            return databaseKey;
        }

        var end = databaseKey.IndexOf('_', 2);
        return end > 2 ? databaseKey[(end + 1)..] : databaseKey;
    }

    public RealtimeChangePayload? ToPayload(string databaseKey, OpLogEntry entry, bool includeDocument)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (MapEventType(entry.Kind) is not { } eventType || entry.DocId is not { Length: > 0 } documentId)
        {
            return null;
        }

        var includeDoc = includeDocument && !string.Equals(eventType, RealtimeEventTypes.Delete, StringComparison.Ordinal);
        var document = includeDoc ? ParseDocument(entry.Payload) : null;
        var databaseName = DatabaseNameOf(databaseKey);
        var timestamp = ParseTimestamp(entry.CreatedAt);
        var serialized = SerializePayloadUtf8(entry, eventType, databaseName, documentId, timestamp, includeDoc);
        return new RealtimeChangePayload(
            entry.Seq,
            entry.Hlc,
            entry.OpId,
            entry.OriginNode,
            eventType,
            databaseName,
            entry.Collection,
            documentId,
            document,
            timestamp)
        {
            SerializedUtf8 = serialized,
        };
    }

    internal RealtimeChangePayload? ToSerializedPayload(string databaseKey, OpLogEntry entry, bool includeDocument)
    {
        if (MapEventType(entry.Kind) is not { } eventType || entry.DocId is not { Length: > 0 } documentId)
        {
            return null;
        }

        var includeDoc = includeDocument && !string.Equals(eventType, RealtimeEventTypes.Delete, StringComparison.Ordinal);
        var databaseName = DatabaseNameOf(databaseKey);
        var timestamp = ParseTimestamp(entry.CreatedAt);
        var serialized = SerializePayloadUtf8(entry, eventType, databaseName, documentId, timestamp, includeDoc);
        return new RealtimeChangePayload(
            entry.Seq,
            entry.Hlc,
            entry.OpId,
            entry.OriginNode,
            eventType,
            databaseName,
            entry.Collection,
            documentId,
            null,
            timestamp)
        {
            SerializedUtf8 = serialized,
        };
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
        _systemChanges.Writer.TryComplete();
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

    private SubscribeOutcome Subscribe(string topic, RealtimeTopicKey topicKey, RealtimeSubscriberIdentity identity)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Reject(new RealtimeCapacityExceeded(Config.MaxSubscribers, RealtimeAdmission.CapacityRetryAfter));
        }

        var subscription = new RealtimeSubscription(topic, topicKey, Config.SubscriberBuffer, identity, Release);
        return _admission.TryAcquire(identity, subscription.Terminate, subscription.RequestReauthorization) switch
        {
            RealtimeLease lease => Attach(subscription, lease),
            RealtimeCapacityExceeded rejected => Reject(rejected),
        };
    }

    private SubscribeOutcome Attach(RealtimeSubscription subscription, RealtimeLease lease)
    {
        var key = subscription.TopicKey;
        lock (_topicLock)
        {
            subscription.Lease = lease;
            Interlocked.Increment(ref _activeSubscribers);
            AdjustScopeCount(key.Scope, 1);
            _topics[key] = _topics.TryGetValue(key, out var existing) ? [.. existing, subscription] : [subscription];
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
        var key = subscription.TopicKey;
        lock (_topicLock)
        {
            lease = subscription.Lease;
            subscription.Lease = null;
            if (_topics.TryGetValue(key, out var existing))
            {
                var index = Array.IndexOf(existing, subscription);
                if (index >= 0)
                {
                    AdjustScopeCount(key.Scope, -1);
                    if (existing.Length == 1)
                    {
                        _topics.TryRemove(key, out _);
                    }
                    else
                    {
                        _topics[key] = [.. existing[..index], .. existing[(index + 1)..]];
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

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        var projectId = ProjectWideIdOf(restored.DatabaseKey);
        foreach (var (key, subscribers) in _topics)
        {
            var matches = key.Scope == RealtimeTopicScope.Project
                ? projectId is not null && key.Primary == projectId
                : key.Scope is RealtimeTopicScope.Collection or RealtimeTopicScope.Database && key.Primary == restored.DatabaseKey;
            if (!matches)
            {
                continue;
            }

            foreach (var subscription in subscribers)
            {
                subscription.Terminate(RealtimeEventTypes.Overflow, "restore_epoch_changed");
            }
        }
    }

    private void OnCommitted(CommittedDispatch item)
    {
        if (_admission.ActiveSubscribers == 0)
        {
            return;
        }

        var batch = item.Batch;
        if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey))
        {
            if (_topics.IsEmpty)
            {
                return;
            }

            try
            {
                DispatchNonSystem(batch);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _listenerFailures);
                LogDispatchFailed(_logger, batch.DatabaseKey, ex);
            }

            return;
        }

        if (!_systemChanges.Writer.TryWrite(item) && Volatile.Read(ref _disposed) == 0)
        {
            Interlocked.Increment(ref _droppedBatches);
            try
            {
                _admission.HandleSystemChanges(batch, () => _authCache.InvalidateFor(batch, item.Remote));
            }
            finally
            {
                RequireSystemSubscriberResync();
            }
        }
    }

    private async Task DispatchSystemChangesAsync()
    {
        await foreach (var item in _systemChanges.Reader.ReadAllAsync())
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

    private void RequireSystemSubscriberResync()
    {
        var subscribers = Lookup(SystemTopicKey);
        if (subscribers is null)
        {
            return;
        }

        for (var i = 0; i < subscribers.Length; i++)
        {
            subscribers[i].RequireResync();
        }

        LogQueueOverflow(_logger, Config.DispatchQueueCapacity, subscribers.Length);
    }

    private void TerminateInvalidatedSubscribers(
        string databaseKey,
        string collection,
        bool hasCollectionSubscribers,
        RealtimeSubscription[]? databaseSubscribers,
        RealtimeSubscription[]? projectSubscribers)
    {
        if (hasCollectionSubscribers && Lookup(new RealtimeTopicKey(RealtimeTopicScope.Collection, databaseKey, collection)) is { } collectionSubscribers)
        {
            foreach (var subscription in collectionSubscribers)
            {
                subscription.Terminate(RealtimeEventTypes.Overflow, CommittedOpBatch.CollectionInvalidated);
            }
        }

        if (databaseSubscribers is not null)
        {
            foreach (var subscription in databaseSubscribers)
            {
                subscription.Terminate(RealtimeEventTypes.Overflow, CommittedOpBatch.CollectionInvalidated);
            }
        }

        if (projectSubscribers is not null)
        {
            foreach (var subscription in projectSubscribers)
            {
                subscription.Terminate(RealtimeEventTypes.Overflow, CommittedOpBatch.CollectionInvalidated);
            }
        }
    }

    public static string WatchKey(string collection, string documentId) => RealtimeAdmission.WatchKey(collection, documentId);

    private void DispatchNonSystem(CommittedOpBatch batch)
    {
        var databaseKey = batch.DatabaseKey;
        var hasCollectionSubscribers = Volatile.Read(ref _collectionSubscribers) > 0;
        var databaseSubscribers = Volatile.Read(ref _databaseSubscribers) > 0
            ? Lookup(new RealtimeTopicKey(RealtimeTopicScope.Database, databaseKey, string.Empty))
            : null;
        var projectSubscribers = Volatile.Read(ref _projectSubscribers) > 0 && ProjectWideIdOf(databaseKey) is { } projectId
            ? Lookup(new RealtimeTopicKey(RealtimeTopicScope.Project, projectId, string.Empty))
            : null;
        if (!hasCollectionSubscribers && databaseSubscribers is null && projectSubscribers is null)
        {
            return;
        }

        var databaseName = DatabaseNameOf(databaseKey);
        foreach (var entry in batch.Entries)
        {
            if (entry.Kind == CommittedOpBatch.CollectionInvalidated)
            {
                TerminateInvalidatedSubscribers(databaseKey, entry.Collection, hasCollectionSubscribers, databaseSubscribers, projectSubscribers);
                continue;
            }

            if (MapEventType(entry.Kind) is not { } eventType || entry.DocId is not { Length: > 0 } documentId)
            {
                continue;
            }

            var collectionSubscribers = hasCollectionSubscribers
                ? Lookup(new RealtimeTopicKey(RealtimeTopicScope.Collection, databaseKey, entry.Collection))
                : null;
            if (collectionSubscribers is null && databaseSubscribers is null && projectSubscribers is null)
            {
                continue;
            }

            var includeDoc = !string.Equals(eventType, RealtimeEventTypes.Delete, StringComparison.Ordinal);
            var timestamp = ParseTimestamp(entry.CreatedAt);
            var serialized = SerializePayloadUtf8(entry, eventType, databaseName, documentId, timestamp, includeDoc);
            var payload = new RealtimeChangePayload(
                entry.Seq,
                entry.Hlc,
                entry.OpId,
                entry.OriginNode,
                eventType,
                databaseName,
                entry.Collection,
                documentId,
                null,
                timestamp)
            {
                SerializedUtf8 = serialized,
            };

            Publish(collectionSubscribers, payload);
            Publish(databaseSubscribers, payload);
            Publish(projectSubscribers, payload);
        }
    }

    private void Dispatch(CommittedDispatch item)
    {
        var batch = item.Batch;
        var databaseKey = batch.DatabaseKey;
        var isSystem = PlatformStorage.IsIdentityStore(databaseKey);
        if (isSystem)
        {
            _admission.HandleSystemChanges(batch, () => _authCache.InvalidateFor(batch, item.Remote));
        }

        var databaseSubscribers = isSystem ? null : Lookup(new RealtimeTopicKey(RealtimeTopicScope.Database, databaseKey, string.Empty));
        var projectSubscribers = isSystem || ProjectWideIdOf(databaseKey) is not { } projectId
            ? null
            : Lookup(new RealtimeTopicKey(RealtimeTopicScope.Project, projectId, string.Empty));
        var systemSubscribers = isSystem ? Lookup(SystemTopicKey) : null;
        foreach (var entry in batch.Entries)
        {
            if (MapEventType(entry.Kind) is null)
            {
                continue;
            }

            var collectionSubscribers = isSystem ? null : Lookup(new RealtimeTopicKey(RealtimeTopicScope.Collection, databaseKey, entry.Collection));
            if (collectionSubscribers is null && databaseSubscribers is null && projectSubscribers is null && systemSubscribers is null)
            {
                continue;
            }

            if (ToSerializedPayload(databaseKey, entry, includeDocument: !isSystem) is not { } payload)
            {
                continue;
            }

            if (isSystem)
            {
                payload = payload with { SystemScope = SystemChangeScopes.Resolve(payload.Collection, payload.DocumentId, payload.EventType, entry.Payload) };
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

    private RealtimeSubscription[]? Lookup(RealtimeTopicKey key) =>
        _topics.TryGetValue(key, out var subscribers) && subscribers.Length > 0 ? subscribers : null;

    private DateTimeOffset ParseTimestamp(string createdAt) =>
        DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : _timeProvider.GetUtcNow();

    private static byte[] SerializePayloadUtf8(
        OpLogEntry entry,
        string eventType,
        string databaseName,
        string documentId,
        DateTimeOffset timestamp,
        bool includeDocument)
    {
        byte[]? rentedPayload = null;
        var rawSliceStart = 0;
        var rawSliceLength = 0;
        var hasRawSlice = false;
        var needsFallbackParse = false;

        if (includeDocument && !string.IsNullOrEmpty(entry.Payload))
        {
            var maxBytes = Encoding.UTF8.GetMaxByteCount(entry.Payload.Length);
            rentedPayload = ArrayPool<byte>.Shared.Rent(maxBytes);
            var payloadByteCount = Encoding.UTF8.GetBytes(entry.Payload, rentedPayload);
            var status = TryExtractDocumentDataSlice(rentedPayload.AsSpan(0, payloadByteCount), out rawSliceStart, out rawSliceLength);
            hasRawSlice = status == 1;
            needsFallbackParse = status == 2;
        }

        var buffer = AcquireSerializeBuffer();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteNumber("seq"u8, entry.Seq);
                writer.WriteNumber("hlc"u8, entry.Hlc);
                writer.WriteString("opId"u8, entry.OpId);
                writer.WriteString("originNode"u8, entry.OriginNode);
                writer.WriteString("eventType"u8, eventType);
                writer.WriteString("database"u8, databaseName);
                writer.WriteString("collection"u8, entry.Collection);
                writer.WriteString("documentId"u8, documentId);
                if (hasRawSlice && rentedPayload is not null)
                {
                    writer.WritePropertyName("document"u8);
                    writer.WriteRawValue(rentedPayload.AsSpan(rawSliceStart, rawSliceLength), skipInputValidation: true);
                }
                else if (needsFallbackParse && ParseDocument(entry.Payload) is { } doc)
                {
                    writer.WritePropertyName("document"u8);
                    doc.WriteTo(writer);
                }

                writer.WriteString("timestamp"u8, timestamp);
                writer.WriteEndObject();
            }

            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            ReleaseSerializeBuffer(buffer);
            if (rentedPayload is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedPayload);
            }
        }
    }

    private static int TryExtractDocumentDataSlice(ReadOnlySpan<byte> payloadUtf8, out int start, out int length)
    {
        start = 0;
        length = 0;
        try
        {
            var reader = new Utf8JsonReader(payloadUtf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return 0;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject || reader.TokenType != JsonTokenType.PropertyName)
                {
                    return 0;
                }

                if (reader.ValueTextEquals("data"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                    {
                        return 0;
                    }

                    var tokenStart = (int)reader.TokenStartIndex;
                    reader.Skip();
                    var tokenEnd = (int)reader.BytesConsumed;
                    var sliceLength = tokenEnd - tokenStart;
                    if (payloadUtf8.Slice(tokenStart, sliceLength).IndexOfAny((byte)'\n', (byte)'\r') >= 0)
                    {
                        return 2;
                    }

                    start = tokenStart;
                    length = sliceLength;
                    return 1;
                }

                if (!reader.Read())
                {
                    return 0;
                }

                reader.Skip();
            }
        }
        catch (JsonException)
        {
        }

        return 0;
    }

    private static ArrayBufferWriter<byte> AcquireSerializeBuffer()
    {
        var buffer = _tlsSerializeBuffer;
        if (buffer is not null)
        {
            _tlsSerializeBuffer = null;
            buffer.ResetWrittenCount();
            return buffer;
        }

        return new ArrayBufferWriter<byte>(512);
    }

    private static void ReleaseSerializeBuffer(ArrayBufferWriter<byte> buffer)
    {
        if (buffer.Capacity <= MaxRetainedBufferBytes)
        {
            buffer.ResetWrittenCount();
            _tlsSerializeBuffer = buffer;
        }
    }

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

    private void AdjustScopeCount(RealtimeTopicScope scope, int delta)
    {
        switch (scope)
        {
            case RealtimeTopicScope.Collection:
                Interlocked.Add(ref _collectionSubscribers, delta);
                break;
            case RealtimeTopicScope.Database:
                Interlocked.Add(ref _databaseSubscribers, delta);
                break;
            case RealtimeTopicScope.Project:
                Interlocked.Add(ref _projectSubscribers, delta);
                break;
        }
    }

    private static string CollectionTopic(string databaseKey, string collection) =>
        string.Concat(CollectionTopicPrefix, databaseKey, TopicSeparatorText, collection);

    private static string DatabaseTopic(string databaseKey) =>
        string.Concat(DatabaseTopicPrefix, databaseKey);

    private static string ProjectTopic(string projectId) =>
        string.Concat(ProjectTopicPrefix, projectId);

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
