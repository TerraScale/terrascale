using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;
using DatabaseDeletedEvent = TerraScale.Server.Infrastructure.DatabaseDeletedEvent;

namespace TerraScale.Server.Features.Webhooks;

public readonly record struct PlatformSource(PlatformEvent Event);

public readonly record struct LifecycleSource(
    string ProjectId,
    string EventType,
    LifecycleEventData Data,
    DateTimeOffset OccurredAt,
    IReadOnlyList<WebhookRecord> Hooks);

public readonly union WebhookSource(PlatformSource, LifecycleSource);

public sealed partial class WebhookEventBridge(
    DocumentEngine engine,
    PlatformEventBus bus,
    SystemStore systemStore,
    WebhookStore store,
    WebhookDispatcher dispatcher,
    WebhookConfig config,
    ServerConfig serverConfig,
    TimeProvider time,
    ILogger<WebhookEventBridge> logger) : BackgroundService
{
    public const int QueueCapacity = 10_000;

    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private readonly WebhookOutboxCursors _outboxCursors = new(Path.Combine(serverConfig.DataDirectory, WebhookOutboxCursors.FileName));
    private readonly CancellationTokenSource _outboxStop = new();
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
                _bridgeStartedAt = time.GetUtcNow();
                _subscriptions.Add(engine.AddLocalCommitListener(OnLocalCommit));
                _subscriptions.Add(engine.AddRemoteApplyListener(OnRemoteApply));
                _subscriptions.Add(engine.AddDatabaseDeletedListener(OnDatabaseDeleted));
                _subscriptions.Add(engine.AddDatabaseRestoredListener(OnDatabaseRestored));
                _subscriptions.Add(engine.AddDatabaseOpenedListener(OnDatabaseOpened));
                _subscriptions.Add(bus.Subscribe(OnPlatformEvent));
            }
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        ReleaseSubscriptions();
        await _outboxStop.CancelAsync();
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
        _outboxStop.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var outboxToken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _outboxStop.Token);
        await Task.WhenAll(RunPlatformAsync(stoppingToken), RunOutboxAsync(outboxToken.Token));
    }

    private async Task RunPlatformAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var source in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await ProcessAsync(source, stoppingToken);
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
                if (batch.Entries.Any(static entry => string.Equals(entry.Collection, DatabasesCollection, StringComparison.Ordinal)))
                {
                    MarkDirty(batch.DatabaseKey);
                }

                return;
            }

            MarkCommitted(batch.DatabaseKey);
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
            if (entry.Collection is WebhookStore.WebhooksCollection)
            {
                store.InvalidateAll();
                MarkHooksChanged();
                return;
            }

            if (entry.Collection is "projects")
            {
                store.InvalidateAll();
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
        PlatformSource platform => await ProcessPlatformAsync(platform.Event, cancellationToken),
        LifecycleSource lifecycle => await ProcessLifecycleAsync(lifecycle, cancellationToken),
    };

    private async ValueTask<int> ProcessLifecycleAsync(LifecycleSource source, CancellationToken cancellationToken)
    {
        if (!AnySubscribes(source.Hooks, [source.EventType]))
        {
            return 0;
        }

        var eventId = WebhookPayloads.NewEventId(source.OccurredAt);
        var payload = WebhookPayloads.Serialize(eventId, source.EventType, source.ProjectId, source.OccurredAt, source.Data);
        return await QueueAsync(source.Hooks, source.ProjectId, eventId, source.EventType, payload, source.OccurredAt, cancellationToken);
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
        var loaded = await store.GetProjectWebhooksAsync(projectId, cancellationToken);
        var hooks = loaded switch
        {
            IReadOnlyList<WebhookRecord> records => records,
            WebhookStorageFailure failure => SkipHooks(failure),
        };
        if (!AnySubscribes(hooks, [eventType]))
        {
            return 0;
        }

        var eventId = WebhookPayloads.NewEventId(occurredAt);
        var payload = WebhookPayloads.Serialize(eventId, eventType, projectId, occurredAt, data);
        return await QueueAsync(hooks, projectId, eventId, eventType, payload, occurredAt, cancellationToken);
    }

    private async ValueTask<int> QueueAsync(
        IReadOnlyList<WebhookRecord> hooks,
        string projectId,
        string eventId,
        string eventType,
        string payload,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var deliveries = new List<NewWebhookDelivery>();
        AddDeliveries(deliveries, hooks, projectId, eventId, eventType, payload, occurredAt);
        return await EnqueueDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted inserted => inserted.Inserted,
            WebhookStorageFailure failure => LogQueueFailure(failure),
        };
    }

    private void AddDeliveries(
        List<NewWebhookDelivery> deliveries,
        IReadOnlyList<WebhookRecord> hooks,
        string projectId,
        string eventId,
        string eventType,
        string payload,
        DateTimeOffset occurredAt)
    {
        var now = time.GetUtcNow();
        foreach (var hook in hooks)
        {
            if (hook.Subscribes(eventType))
            {
                deliveries.Add(new NewWebhookDelivery(
                    WebhookPayloads.DeliveryIdFor(hook.Id, eventId, occurredAt),
                    hook.Id,
                    projectId,
                    engine.NodeId,
                    eventId,
                    eventType,
                    payload,
                    config.MaxAttempts,
                    now));
            }
        }
    }

    private async ValueTask<WebhookInsertOutcome> EnqueueDeliveriesAsync(List<NewWebhookDelivery> deliveries, CancellationToken cancellationToken)
    {
        if (deliveries.Count == 0)
        {
            return new WebhookDeliveriesInserted(0, 0, null);
        }

        return await store.InsertDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted inserted => Inserted(inserted),
            WebhookStorageFailure failure => failure,
        };
    }

    private WebhookDeliveriesInserted Inserted(WebhookDeliveriesInserted inserted)
    {
        if (inserted.Rejection is { } rejection)
        {
            LogDeliveriesRejected(logger, inserted.Rejected, rejection);
        }

        if (inserted.Inserted > 0)
        {
            Interlocked.Add(ref _queued, inserted.Inserted);
            dispatcher.Nudge();
        }

        return inserted;
    }

    private int LogQueueFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(logger, failure.Message);
        return 0;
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

    [LoggerMessage(EventId = 7612, Level = LogLevel.Warning, Message = "Webhook platform event queue is full ({Capacity}); dropped {Dropped} events so far")]
    private static partial void LogQueueFull(ILogger logger, int capacity, long dropped);

    [LoggerMessage(EventId = 7614, Level = LogLevel.Warning, Message = "Webhook event bridge stopped with {Remaining} queued platform events undrained")]
    private static partial void LogDrainIncomplete(ILogger logger, int remaining);

    [LoggerMessage(EventId = 7616, Level = LogLevel.Error, Message = "Webhook outbox rejected {Rejected} invalid deliveries; first: {Rejection}")]
    private static partial void LogDeliveriesRejected(ILogger logger, int rejected, string rejection);

    [LoggerMessage(EventId = 7613, Level = LogLevel.Warning, Message = "Webhook event storage failure: {Detail}")]
    private static partial void LogStorageFailed(ILogger logger, string detail);
}
