using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;
using DatabaseDeletedEvent = TerraScale.Server.Infrastructure.DatabaseDeletedEvent;

namespace TerraScale.Server.Features.Webhooks;

public readonly record struct DocumentBatchSource(string ProjectId, string Database, CommittedOpBatch Batch);

public readonly record struct PlatformSource(PlatformEvent Event);

public readonly record struct LifecycleSource(
    string ProjectId,
    string EventType,
    LifecycleEventData Data,
    DateTimeOffset OccurredAt,
    IReadOnlyList<WebhookRecord>? Hooks);

public readonly union WebhookSource(DocumentBatchSource, PlatformSource, LifecycleSource);

public sealed record DocumentSnapshotShape(string? Id, string? CreatedAt, string? UpdatedAt, Dictionary<string, JsonElement>? Data);

public sealed record DocumentWebhookEvent(string EventType, string DocumentId, DocumentSnapshotShape? Snapshot, int PayloadBytes);

public sealed partial class WebhookEventBridge(
    DocumentEngine engine,
    PlatformEventBus bus,
    SystemStore systemStore,
    WebhookStore store,
    WebhookDispatcher dispatcher,
    WebhookConfig config,
    TimeProvider time,
    ILogger<WebhookEventBridge> logger) : BackgroundService
{
    public const int QueueCapacity = 10_000;

    public const int MaxInlineDocumentBytes = 64 * 1024;

    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private const string ProjectDatabasePrefix = "p_";

    private readonly Channel<WebhookSource> _queue = Channel.CreateBounded<WebhookSource>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly Lock _subscriptionGate = new();
    private readonly List<IDisposable> _subscriptions = [];
    private long _dropped;
    private long _queued;

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public long QueuedDeliveries => Interlocked.Read(ref _queued);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_subscriptionGate)
        {
            if (_subscriptions.Count == 0)
            {
                _subscriptions.Add(engine.AddLocalCommitListener(OnLocalCommit));
                _subscriptions.Add(engine.AddRemoteApplyListener(OnRemoteApply));
                _subscriptions.Add(bus.Subscribe(OnPlatformEvent));
            }
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        ReleaseSubscriptions();
        _queue.Writer.TryComplete();
        if (ExecuteTask is { IsCompleted: false } running)
        {
            await Task.WhenAny(running, Task.Delay(DrainTimeout, time, cancellationToken));
            if (_queue.Reader.Count > 0)
            {
                LogDrainIncomplete(logger, _queue.Reader.Count);
            }
        }

        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        ReleaseSubscriptions();
        base.Dispose();
    }

    public static bool TryParseDatabaseKey(string databaseKey, out string projectId, out string database)
    {
        projectId = string.Empty;
        database = string.Empty;
        if (!databaseKey.StartsWith(ProjectDatabasePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = databaseKey.AsSpan(ProjectDatabasePrefix.Length);
        var separator = rest.IndexOf('_');
        if (separator <= 0 || separator == rest.Length - 1)
        {
            return false;
        }

        projectId = rest[..separator].ToString();
        database = rest[(separator + 1)..].ToString();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var source in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    var queued = await ProcessAsync(source, stoppingToken);
                    if (queued > 0)
                    {
                        Interlocked.Add(ref _queued, queued);
                        dispatcher.Nudge();
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogProcessFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void OnLocalCommit(CommittedOpBatch batch)
    {
        try
        {
            if (string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                InvalidateOnSystemChange(batch);
                DetectDatabaseCreated(batch);
                return;
            }

            if (!TryParseDatabaseKey(batch.DatabaseKey, out var projectId, out var database))
            {
                return;
            }

            DetectCollectionChanges(projectId, database, batch);
            if (!HasDocumentOps(batch.Entries))
            {
                return;
            }

            if (store.TryGetCached(projectId, out var hooks) && !AnySubscribes(hooks, WebhookEventTypes.Document))
            {
                return;
            }

            Enqueue(new DocumentBatchSource(projectId, database, batch));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogListenerFailed(logger, ex);
        }
    }

    private void OnRemoteApply(CommittedOpBatch batch)
    {
        try
        {
            if (string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                InvalidateOnSystemChange(batch);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogListenerFailed(logger, ex);
        }
    }

    private void OnPlatformEvent(PlatformEvent platformEvent)
    {
        var route = platformEvent switch
        {
            FileUploadedEvent uploaded => MayDeliver(uploaded.ProjectId, WebhookEventTypes.FileUploaded),
            FileDeletedEvent deleted => MayDeliver(deleted.ProjectId, WebhookEventTypes.FileDeleted),
            BackupCompletedEvent backup => MayDeliver(backup.ProjectId, WebhookEventTypes.BackupCompleted),
            BackupFailedEvent failed => MayDeliver(failed.ProjectId, WebhookEventTypes.BackupFailed),
            BackupRestoredEvent restored => MayDeliver(restored.ProjectId, WebhookEventTypes.BackupRestored),
            BackupDeletedEvent removed => MayDeliver(removed.ProjectId, WebhookEventTypes.BackupDeleted),
            BillingUpdatedEvent => true,
            DatabaseDeletedEvent deleted => MayDeliver(deleted.ProjectId, WebhookEventTypes.DatabaseDeleted),
            ProjectDeletedEvent project => ForgetAfterNotify(project),
        };
        if (route)
        {
            Enqueue(new PlatformSource(platformEvent));
        }
    }

    private void InvalidateOnSystemChange(CommittedOpBatch batch)
    {
        foreach (var entry in batch.Entries)
        {
            if (entry.Collection is WebhookStore.WebhooksCollection or "projects")
            {
                store.InvalidateAll();
                return;
            }
        }
    }

    private bool MayDeliver(string projectId, string eventType) =>
        !store.TryGetCached(projectId, out var hooks) || AnySubscribes(hooks, [eventType]);

    private bool ForgetAfterNotify(ProjectDeletedEvent project)
    {
        if (store.TryGetCached(project.ProjectId, out var hooks) && AnySubscribes(hooks, [WebhookEventTypes.ProjectDeleted]))
        {
            Enqueue(new LifecycleSource(project.ProjectId, WebhookEventTypes.ProjectDeleted, new LifecycleEventData(), project.OccurredAt, hooks));
        }

        store.Invalidate(project.ProjectId);
        return false;
    }

    private void DetectDatabaseCreated(CommittedOpBatch batch)
    {
        foreach (var entry in batch.Entries)
        {
            if (!string.Equals(entry.Collection, "databases", StringComparison.Ordinal)
                || !string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
                || ParseSnapshot(entry.Payload)?.Data is not { } data
                || !TryReadString(data, "project_id", out var projectId)
                || !TryReadString(data, "name", out var name)
                || !MayDeliver(projectId, WebhookEventTypes.DatabaseCreated))
            {
                continue;
            }

            Enqueue(new LifecycleSource(projectId, WebhookEventTypes.DatabaseCreated, new LifecycleEventData(Database: name), time.GetUtcNow(), null));
        }
    }

    private void DetectCollectionChanges(string projectId, string database, CommittedOpBatch batch)
    {
        foreach (var entry in batch.Entries)
        {
            var eventType = entry.Kind switch
            {
                OpLogKinds.CollectionCreate => WebhookEventTypes.CollectionCreated,
                OpLogKinds.CollectionDrop => WebhookEventTypes.CollectionDeleted,
                _ => null,
            };
            if (eventType is null || entry.Collection.Length == 0 || !MayDeliver(projectId, eventType))
            {
                continue;
            }

            Enqueue(new LifecycleSource(projectId, eventType, new LifecycleEventData(Database: database, Collection: entry.Collection), time.GetUtcNow(), null));
        }
    }

    private static bool TryReadString(Dictionary<string, JsonElement> data, string name, out string value)
    {
        value = string.Empty;
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } text)
        {
            value = text;
            return true;
        }

        return false;
    }

    private void Enqueue(WebhookSource source)
    {
        if (!_queue.Writer.TryWrite(source))
        {
            var dropped = Interlocked.Increment(ref _dropped);
            LogQueueFull(logger, QueueCapacity, dropped);
        }
    }

    private async ValueTask<int> ProcessAsync(WebhookSource source, CancellationToken cancellationToken) => source switch
    {
        DocumentBatchSource documents => await ProcessDocumentsAsync(documents, cancellationToken),
        PlatformSource platform => await ProcessPlatformAsync(platform.Event, cancellationToken),
        LifecycleSource lifecycle => await ProcessLifecycleAsync(lifecycle, cancellationToken),
    };

    private async ValueTask<int> ProcessLifecycleAsync(LifecycleSource source, CancellationToken cancellationToken)
    {
        var hooks = source.Hooks ?? await LoadHooksAsync(source.ProjectId, cancellationToken);
        if (!AnySubscribes(hooks, [source.EventType]))
        {
            return 0;
        }

        var eventId = WebhookPayloads.NewEventId(source.OccurredAt);
        var payload = WebhookPayloads.Serialize(eventId, source.EventType, source.ProjectId, source.OccurredAt, source.Data);
        return await QueueAsync(hooks, source.ProjectId, eventId, source.EventType, payload, cancellationToken);
    }

    private async ValueTask<int> ProcessDocumentsAsync(DocumentBatchSource source, CancellationToken cancellationToken)
    {
        var hooks = await LoadHooksAsync(source.ProjectId, cancellationToken);
        if (!AnySubscribes(hooks, WebhookEventTypes.Document))
        {
            return 0;
        }

        var queued = 0;
        foreach (var entry in source.Batch.Entries)
        {
            if (MapDocumentEntry(entry) is not { } mapped || !AnySubscribes(hooks, [mapped.EventType]))
            {
                continue;
            }

            var include = mapped.PayloadBytes <= MaxInlineDocumentBytes;
            var data = new DocumentEventData(
                source.Database,
                entry.Collection,
                mapped.DocumentId,
                include ? mapped.Snapshot?.Data : null,
                !include);
            var occurredAt = DateTimeOffset.TryParse(entry.CreatedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var committed)
                ? committed
                : time.GetUtcNow();
            var payload = WebhookPayloads.Serialize($"evt_{entry.OpId}", mapped.EventType, source.ProjectId, occurredAt, data);
            queued += await QueueAsync(hooks, source.ProjectId, $"evt_{entry.OpId}", mapped.EventType, payload, cancellationToken);
        }

        return queued;
    }

    private async ValueTask<int> ProcessPlatformAsync(PlatformEvent platformEvent, CancellationToken cancellationToken) => platformEvent switch
    {
        FileUploadedEvent uploaded => await QueueForProjectAsync(
            uploaded.ProjectId,
            WebhookEventTypes.FileUploaded,
            new FileEventData(uploaded.Bucket, uploaded.Key, uploaded.SizeBytes),
            uploaded.OccurredAt,
            cancellationToken),
        FileDeletedEvent deleted => await QueueForProjectAsync(
            deleted.ProjectId,
            WebhookEventTypes.FileDeleted,
            new FileEventData(deleted.Bucket, deleted.Key, null),
            deleted.OccurredAt,
            cancellationToken),
        BackupCompletedEvent backup => await QueueForProjectAsync(
            backup.ProjectId,
            WebhookEventTypes.BackupCompleted,
            new BackupEventData(backup.DatabaseId, backup.ObjectKey, backup.RawBytes, backup.CompressedBytes, backup.RawSha256),
            backup.OccurredAt,
            cancellationToken),
        BackupFailedEvent failed => await QueueForProjectAsync(
            failed.ProjectId,
            WebhookEventTypes.BackupFailed,
            new LifecycleEventData(Database: failed.DatabaseId, BackupId: failed.BackupId, Reason: failed.Reason),
            failed.OccurredAt,
            cancellationToken),
        BackupRestoredEvent restored => await QueueForProjectAsync(
            restored.ProjectId,
            WebhookEventTypes.BackupRestored,
            new LifecycleEventData(Database: restored.DatabaseId, BackupId: restored.BackupId, RestoreEpoch: restored.RestoreEpoch),
            restored.OccurredAt,
            cancellationToken),
        BackupDeletedEvent removed => await QueueForProjectAsync(
            removed.ProjectId,
            WebhookEventTypes.BackupDeleted,
            new LifecycleEventData(Database: removed.DatabaseId, BackupId: removed.BackupId),
            removed.OccurredAt,
            cancellationToken),
        BillingUpdatedEvent billing => await QueueBillingAsync(billing, cancellationToken),
        DatabaseDeletedEvent deleted => await QueueForProjectAsync(
            deleted.ProjectId,
            WebhookEventTypes.DatabaseDeleted,
            new LifecycleEventData(Database: deleted.DatabaseId),
            deleted.OccurredAt,
            cancellationToken),
        ProjectDeletedEvent => 0,
    };

    private async ValueTask<int> QueueBillingAsync(BillingUpdatedEvent billing, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListProjectsAsync(billing.UserId, cancellationToken);
        var projects = listed switch
        {
            IReadOnlyList<ProjectInfo> items => items,
            SystemStorageError error => SkipBilling(error),
        };
        var queued = 0;
        foreach (var project in projects)
        {
            queued += await QueueForProjectAsync(
                project.Id,
                WebhookEventTypes.BillingUpdated,
                new BillingEventData(billing.UserId, billing.PlanSlug, billing.Status),
                billing.OccurredAt,
                cancellationToken);
        }

        return queued;
    }

    private ProjectInfo[] SkipBilling(SystemStorageError error)
    {
        LogStorageFailed(logger, error.Message);
        return [];
    }

    private async ValueTask<int> QueueForProjectAsync<TData>(
        string projectId,
        string eventType,
        TData data,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var hooks = await LoadHooksAsync(projectId, cancellationToken);
        if (!AnySubscribes(hooks, [eventType]))
        {
            return 0;
        }

        var eventId = WebhookPayloads.NewEventId(occurredAt);
        var payload = WebhookPayloads.Serialize(eventId, eventType, projectId, occurredAt, data);
        return await QueueAsync(hooks, projectId, eventId, eventType, payload, cancellationToken);
    }

    private async ValueTask<int> QueueAsync(
        IReadOnlyList<WebhookRecord> hooks,
        string projectId,
        string eventId,
        string eventType,
        string payload,
        CancellationToken cancellationToken)
    {
        var queued = 0;
        foreach (var hook in hooks)
        {
            if (!hook.Subscribes(eventType))
            {
                continue;
            }

            var inserted = await store.InsertDeliveryAsync(
                new NewWebhookDelivery(
                    WebhookPayloads.NewDeliveryId(time.GetUtcNow()),
                    hook.Id,
                    projectId,
                    engine.NodeId,
                    eventId,
                    eventType,
                    payload,
                    config.MaxAttempts,
                    time.GetUtcNow()),
                cancellationToken);
            queued += inserted switch
            {
                WebhookDeliveryRecord => 1,
                WebhookLeaseLost => 0,
                WebhookNotFound => 0,
                WebhookStorageFailure failure => LogQueueFailure(failure),
            };
        }

        return queued;
    }

    private int LogQueueFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(logger, failure.Message);
        return 0;
    }

    private async ValueTask<IReadOnlyList<WebhookRecord>> LoadHooksAsync(string projectId, CancellationToken cancellationToken)
    {
        var loaded = await store.GetProjectWebhooksAsync(projectId, cancellationToken);
        return loaded switch
        {
            IReadOnlyList<WebhookRecord> hooks => hooks,
            WebhookStorageFailure failure => SkipHooks(failure),
        };
    }

    private WebhookRecord[] SkipHooks(WebhookStorageFailure failure)
    {
        LogStorageFailed(logger, failure.Message);
        return [];
    }

    private static bool AnySubscribes(IReadOnlyList<WebhookRecord> hooks, IReadOnlyList<string> eventTypes)
    {
        foreach (var hook in hooks)
        {
            foreach (var eventType in eventTypes)
            {
                if (hook.Subscribes(eventType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasDocumentOps(IReadOnlyList<OpLogEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (IsDocumentKind(entry.Kind))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDocumentKind(string kind) =>
        kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete;

    private static DocumentWebhookEvent? MapDocumentEntry(OpLogEntry entry)
    {
        if (!IsDocumentKind(entry.Kind))
        {
            return null;
        }

        if (entry.Kind == OpLogKinds.DocumentDelete)
        {
            return new DocumentWebhookEvent(WebhookEventTypes.DocumentDeleted, entry.DocId ?? string.Empty, null, 0);
        }

        var snapshot = ParseSnapshot(entry.Payload);
        var documentId = entry.DocId ?? snapshot?.Id ?? string.Empty;
        var eventType = entry.Kind == OpLogKinds.DocumentInsert
            || (entry.Kind == OpLogKinds.DocumentUpsert
                && snapshot is { CreatedAt: { } created, UpdatedAt: { } updated }
                && string.Equals(created, updated, StringComparison.Ordinal))
            ? WebhookEventTypes.DocumentCreated
            : WebhookEventTypes.DocumentUpdated;
        return new DocumentWebhookEvent(eventType, documentId, snapshot, System.Text.Encoding.UTF8.GetByteCount(entry.Payload));
    }

    private static DocumentSnapshotShape? ParseSnapshot(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<DocumentSnapshotShape>(payload, ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ReleaseSubscriptions()
    {
        IDisposable[] released;
        lock (_subscriptionGate)
        {
            released = [.. _subscriptions];
            _subscriptions.Clear();
        }

        foreach (var subscription in released)
        {
            subscription.Dispose();
        }
    }

    [LoggerMessage(EventId = 7610, Level = LogLevel.Error, Message = "Webhook event listener failed")]
    private static partial void LogListenerFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7611, Level = LogLevel.Error, Message = "Webhook event processing failed")]
    private static partial void LogProcessFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7612, Level = LogLevel.Warning, Message = "Webhook event queue is full ({Capacity}); dropped {Dropped} events so far")]
    private static partial void LogQueueFull(ILogger logger, int capacity, long dropped);

    [LoggerMessage(EventId = 7614, Level = LogLevel.Warning, Message = "Webhook event bridge stopped with {Remaining} queued events undrained")]
    private static partial void LogDrainIncomplete(ILogger logger, int remaining);

    [LoggerMessage(EventId = 7613, Level = LogLevel.Warning, Message = "Webhook event storage failure: {Detail}")]
    private static partial void LogStorageFailed(ILogger logger, string detail);
}
