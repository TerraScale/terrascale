using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using DatabaseDeletedEvent = TerraScale.Server.Infrastructure.DatabaseDeletedEvent;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge(
    DocumentEngine engine,
    PlatformEventBus bus,
    SystemStore systemStore,
    WebhookStore store,
    WebhookDispatcher dispatcher,
    WebhookTakeover takeover,
    WebhookConfig config,
    LiveDatabasePin pins,
    TieredStorageStore tiers,
    TimeProvider time,
    ILogger<WebhookEventBridge> logger) : BackgroundService
{
    public const int PlatformEventCapacity = 10_000;

    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _outboxStop = new();
    private readonly Channel<PlatformEvent> _platformEvents = Channel.CreateBounded<PlatformEvent>(new BoundedChannelOptions(PlatformEventCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly Lock _subscriptionGate = new();
    private readonly List<IDisposable> _subscriptions = [];
    private const int ContentionWarnThreshold = 3;

    private readonly ConcurrentDictionary<string, byte> _knownDatabases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _contentionStreaks = new(StringComparer.Ordinal);
    private static readonly TimeSpan SystemScanNudge = TimeSpan.FromMinutes(1);

    private int _knownDatabasesSeeded;
    private long _dropped;
    private long _systemScanNudgedAt;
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
                _subscriptions.Add(engine.AddDatabaseOpenedListener(OnDatabaseOpened));
                _subscriptions.Add(engine.AddDatabaseDeletedListener(OnEngineDatabaseDeleted));
                _subscriptions.Add(bus.Subscribe(OnPlatformEvent));
            }
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        ReleaseSubscriptions();
        await _outboxStop.CancelAsync();
        _platformEvents.Writer.TryComplete();
        if (ExecuteTask is { IsCompleted: false } running)
        {
            await Task.WhenAny(running, Task.Delay(DrainTimeout, time, cancellationToken));
            if (_platformEvents.Reader.Count > 0)
            {
                LogDrainIncomplete(logger, _platformEvents.Reader.Count);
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
        await Task.WhenAll(
            RunPlatformAsync(stoppingToken),
            RunOutboxAsync(outboxToken.Token),
            RunAdvanceSyncLoopAsync(outboxToken.Token),
            RunHydrationsAsync(outboxToken.Token));
    }

    private async Task RunPlatformAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var platformEvent in _platformEvents.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await ProcessPlatformAsync(platformEvent, stoppingToken);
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
        if (UserPools.PoolNames.IsPoolKey(batch.DatabaseKey))
        {
            return;
        }

        try
        {
            if (string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                InvalidateOnSystemChange(batch);
                if (batch.Entries.Any(static entry => string.Equals(entry.Collection, DatabasesCollection, StringComparison.Ordinal)) || SystemScanDue())
                {
                    MarkDirty(batch.DatabaseKey);
                }

                return;
            }

            if (PlatformStorage.IsSplit && string.Equals(batch.DatabaseKey, PlatformStorage.AuthDbKey, StringComparison.Ordinal))
            {
                InvalidateOnSystemChange(batch);
                return;
            }

            _knownDatabases.TryAdd(batch.DatabaseKey, 0);
            MarkCommitted(batch.DatabaseKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogListenerFailed(logger, ex);
        }
    }

    private bool SystemScanDue()
    {
        var now = time.GetUtcNow().UtcTicks;
        var last = Interlocked.Read(ref _systemScanNudgedAt);
        return now - last >= SystemScanNudge.Ticks && Interlocked.CompareExchange(ref _systemScanNudgedAt, now, last) == last;
    }

    private void OnRemoteApply(CommittedOpBatch batch)
    {
        if (UserPools.PoolNames.IsPoolKey(batch.DatabaseKey))
        {
            return;
        }

        try
        {
            if (string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                InvalidateOnSystemChange(batch);
                if (SystemScanDue())
                {
                    MarkDirty(batch.DatabaseKey);
                }
            }
            else if (PlatformStorage.IsSplit && string.Equals(batch.DatabaseKey, PlatformStorage.AuthDbKey, StringComparison.Ordinal))
            {
                InvalidateOnSystemChange(batch);
            }
            else
            {
                _knownDatabases.TryAdd(batch.DatabaseKey, 0);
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
            UsageThresholdEvent usage => usage.TargetProjects.Any(target => MayDeliver(target, WebhookEventTypes.UsageThreshold)),
            DatabaseDeletedEvent deleted => !deleted.UnfinishedFork && MayDeliver(deleted.ProjectId, WebhookEventTypes.DatabaseDeleted),
            ProjectDeletedEvent project => Forget(project.ProjectId),
        };
        if (route)
        {
            BufferPlatformEventOrDrop(platformEvent);
        }
    }

    private void InvalidateOnSystemChange(CommittedOpBatch batch)
    {
        foreach (var entry in batch.Entries)
        {
            if (entry.Collection is WebhookStore.WebhooksCollection
                || (entry.Collection is AuthLedger.Collection && entry.DocId?.StartsWith(AuthLedger.WebhookPrefix, StringComparison.Ordinal) == true))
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

    private bool Forget(string projectId)
    {
        store.Invalidate(projectId);
        return false;
    }

    private void BufferPlatformEventOrDrop(PlatformEvent platformEvent)
    {
        if (!_platformEvents.Writer.TryWrite(platformEvent))
        {
            var dropped = Interlocked.Increment(ref _dropped);
            LogQueueFull(logger, PlatformEventCapacity, dropped);
        }
    }

    private async ValueTask<int> ProcessPlatformAsync(PlatformEvent platformEvent, CancellationToken cancellationToken) => platformEvent switch
    {
        FileUploadedEvent uploaded => await QueueForProjectAsync(
            uploaded.ProjectId,
            null,
            WebhookEventTypes.FileUploaded,
            new FileEventData(uploaded.Bucket, uploaded.Key, uploaded.SizeBytes, uploaded.TenantId),
            uploaded.OccurredAt,
            cancellationToken),
        FileDeletedEvent deleted => await QueueForProjectAsync(
            deleted.ProjectId,
            null,
            WebhookEventTypes.FileDeleted,
            new FileEventData(deleted.Bucket, deleted.Key, null, deleted.TenantId),
            deleted.OccurredAt,
            cancellationToken),
        BackupCompletedEvent backup => await QueueForProjectAsync(
            backup.ProjectId,
            backup.DatabaseId,
            WebhookEventTypes.BackupCompleted,
            new BackupEventData(backup.DatabaseId, backup.ObjectKey, backup.RawBytes, backup.CompressedBytes, backup.RawSha256),
            backup.OccurredAt,
            cancellationToken),
        BackupFailedEvent failed => await QueueForProjectAsync(
            failed.ProjectId,
            failed.DatabaseId,
            WebhookEventTypes.BackupFailed,
            new LifecycleEventData(Database: failed.DatabaseId, BackupId: failed.BackupId, Reason: failed.Reason),
            failed.OccurredAt,
            cancellationToken),
        BackupRestoredEvent restored => await QueueForProjectAsync(
            restored.ProjectId,
            restored.DatabaseId,
            WebhookEventTypes.BackupRestored,
            new LifecycleEventData(Database: restored.DatabaseId, BackupId: restored.BackupId, RestoreEpoch: restored.RestoreEpoch),
            restored.OccurredAt,
            cancellationToken),
        BackupDeletedEvent removed => await QueueForProjectAsync(
            removed.ProjectId,
            removed.DatabaseId,
            WebhookEventTypes.BackupDeleted,
            new LifecycleEventData(Database: removed.DatabaseId, BackupId: removed.BackupId),
            removed.OccurredAt,
            cancellationToken),
        BillingUpdatedEvent billing => await QueueBillingAsync(billing, cancellationToken),
        UsageThresholdEvent usage => await QueueUsageThresholdAsync(usage, cancellationToken),
        DatabaseDeletedEvent deleted => await QueueForProjectAsync(
            deleted.ProjectId,
            deleted.DatabaseName,
            WebhookEventTypes.DatabaseDeleted,
            new LifecycleEventData(Database: deleted.DatabaseName),
            deleted.OccurredAt,
            cancellationToken),
        ProjectDeletedEvent => 0,
    };

    private async ValueTask<int> QueueBillingAsync(BillingUpdatedEvent billing, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListOwnedProjectIdsAsync(billing.UserId, cancellationToken);
        var projects = listed switch
        {
            string[] ids => ids,
            SystemStorageError error => SkipBilling(error),
        };
        var queued = 0;
        foreach (var projectId in projects)
        {
            queued += await QueueForProjectAsync(
                projectId,
                null,
                WebhookEventTypes.BillingUpdated,
                new BillingEventData(billing.UserId, billing.PlanSlug, billing.Status),
                billing.OccurredAt,
                cancellationToken);
        }

        return queued;
    }

    private async ValueTask<int> QueueUsageThresholdAsync(UsageThresholdEvent usage, CancellationToken cancellationToken)
    {
        var data = new UsageThresholdEventData(
            usage.OwnerId,
            usage.ProjectId,
            usage.Resource,
            usage.PlanSlug,
            usage.Percent,
            usage.Used,
            usage.Limit,
            usage.Period,
            usage.AssignedPlan);
        var queued = 0;
        foreach (var target in usage.TargetProjects)
        {
            queued += await QueueForProjectAsync(target, null, WebhookEventTypes.UsageThreshold, data, usage.OccurredAt, cancellationToken);
        }

        return queued;
    }

    private string[] SkipBilling(SystemStorageError error)
    {
        ReportStorageFailure("list_projects", SystemStore.SystemDb, error.Message);
        return [];
    }

    private async ValueTask<int> QueueForProjectAsync<TData>(
        string projectId,
        string? database,
        string eventType,
        TData data,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var loaded = await store.GetProjectWebhooksAsync(projectId, cancellationToken);
        var hooks = loaded switch
        {
            IReadOnlyList<WebhookRecord> records => records,
            WebhookStorageFailure failure => SkipHooks(projectId, failure),
        };
        if (!hooks.Any(hook => hook.Receives(eventType, database)))
        {
            return 0;
        }

        var eventId = WebhookPayloads.NewEventId(occurredAt);
        var payload = WebhookPayloads.Serialize(eventId, eventType, projectId, occurredAt, data);
        return await QueueAsync(hooks, projectId, database, eventId, eventType, payload, occurredAt, cancellationToken);
    }

    private async ValueTask<int> QueueAsync(
        IReadOnlyList<WebhookRecord> hooks,
        string projectId,
        string? database,
        string eventId,
        string eventType,
        string payload,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var deliveries = new List<NewWebhookDelivery>();
        AddDeliveries(deliveries, hooks, projectId, database, eventId, eventType, payload, occurredAt);
        var target = database is { Length: > 0 } ? SystemStore.ResolveEngineKey(projectId, database) : projectId;
        return await PersistDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted inserted => inserted.Inserted,
            WebhookStorageFailure failure => LogQueueFailure(target, failure),
        };
    }

    private void AddDeliveries(
        List<NewWebhookDelivery> deliveries,
        IReadOnlyList<WebhookRecord> hooks,
        string projectId,
        string? database,
        string eventId,
        string eventType,
        string payload,
        DateTimeOffset occurredAt)
    {
        var now = time.GetUtcNow();
        foreach (var hook in hooks)
        {
            if (hook.Receives(eventType, database))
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

    private async ValueTask<WebhookInsertOutcome> PersistDeliveriesAsync(List<NewWebhookDelivery> deliveries, CancellationToken cancellationToken)
    {
        if (deliveries.Count == 0)
        {
            return new WebhookDeliveriesInserted(0, 0, null);
        }

        return await store.InsertDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted inserted => Inserted(inserted, deliveries),
            WebhookStorageFailure failure => failure,
        };
    }

    private WebhookDeliveriesInserted Inserted(WebhookDeliveriesInserted inserted, List<NewWebhookDelivery> deliveries)
    {
        if (inserted.Rejection is { } rejection)
        {
            LogDeliveriesRejected(logger, inserted.Rejected, rejection);
        }

        Interlocked.Add(ref _queued, inserted.Inserted);
        if (inserted.Records is { Count: > 0 } records && inserted.Inserted == deliveries.Count)
        {
            dispatcher.ScheduleSavedDeliveries(records);
        }
        else
        {
            dispatcher.ScheduleHookScans(deliveries);
        }

        return inserted;
    }

    private int LogQueueFailure(string databaseKey, WebhookStorageFailure failure)
    {
        ReportStorageFailure("queue_deliveries", databaseKey, failure.Message);
        return 0;
    }

    private WebhookRecord[] SkipHooks(string projectId, WebhookStorageFailure failure)
    {
        ReportStorageFailure("load_hooks", projectId, failure.Message);
        return [];
    }

    private void ClearContention(string databaseKey) => _contentionStreaks.TryRemove(databaseKey, out _);

    private void ReportStorageFailure(string operation, string databaseKey, string detail, bool contended = false)
    {
        if (contended)
        {
            var streak = _contentionStreaks.AddOrUpdate(databaseKey, 1, static (_, count) => count + 1);
            if (streak < ContentionWarnThreshold)
            {
                LogStorageDeferred(logger, operation, databaseKey, detail);
                return;
            }
        }

        LogStorageFailed(logger, operation, databaseKey, detail);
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

    [LoggerMessage(EventId = 7613, Level = LogLevel.Warning, Message = "Webhook event storage failure during {Operation} for {DatabaseKey}: {Detail}")]
    private static partial void LogStorageFailed(ILogger logger, string operation, string databaseKey, string detail);

    [LoggerMessage(EventId = 7662, Level = LogLevel.Debug, Message = "Webhook outbox deferred during {Operation} for {DatabaseKey}: {Detail}")]
    private static partial void LogStorageDeferred(ILogger logger, string operation, string databaseKey, string detail);

    [LoggerMessage(EventId = 7663, Level = LogLevel.Debug, Message = "Webhook outbox waiting for fork database {DatabaseKey} to finish preparing")]
    private static partial void LogForkPreparing(ILogger logger, string databaseKey);
}
