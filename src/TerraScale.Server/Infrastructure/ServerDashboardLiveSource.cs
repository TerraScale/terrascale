using System.Collections.Frozen;
using TerraScale.Ui.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Infrastructure;

public sealed partial class ServerDashboardLiveSource(
    ChangeStreamHub hub,
    PlatformEventBus bus,
    MetricsAggregator metrics,
    PlatformBootstrap platformBootstrap,
    ILogger<ServerDashboardLiveSource> logger) : IDashboardLiveSource
{
    private static readonly FrozenSet<string> DashboardSystemCollections = new[]
    {
        "projects",
        "api_keys",
        "databases",
        "buckets",
        "oauth_clients",
        "subscriptions",
        "plans",
        "webhooks",
        "webhook_deliveries",
        "project_members",
        "project_invites",
        "audit_logs",
        MailOutboxStore.CollectionName,
    }.ToFrozenSet(StringComparer.Ordinal);

    public IDisposable Subscribe(string? projectId, string? userId, Action<DashboardLiveEvent> onEvent)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        var scopedProject = projectId is { Length: > 0 } ? projectId : null;
        var scopedUser = userId is { Length: > 0 } ? userId : null;
        var audience = new LiveAudience(
            scopedProject,
            scopedUser,
            scopedProject is { } pid && PlatformIdentity.IsPlatformProject(pid) && platformBootstrap.IsPlatformOwner(scopedUser));
        var subscription = new LiveSubscription();
        subscription.Add(bus.Subscribe(platformEvent =>
        {
            if (ToLive(platformEvent) is { } live && audience.Accepts(live))
            {
                onEvent(live);
            }
        }));
        subscription.Add(metrics.SubscribeProjectMetrics(flushed =>
        {
            if (audience.ProjectId is { } scope && string.Equals(flushed, scope, StringComparison.Ordinal))
            {
                onEvent(new DashboardLiveEvent(DashboardLiveKinds.MetricsFlushed, flushed, null, null));
            }
        }));
        if (audience.ProjectId is { } project)
        {
            _ = Attach(subscription, hub.SubscribeProject(project), payload =>
                onEvent(new DashboardLiveEvent(DocumentKind(payload.EventType), project, payload.Database, payload.Collection)));
        }

        _ = Attach(subscription, hub.SubscribeSystem(), payload =>
        {
            if (SystemLive(payload, audience) is { } live)
            {
                onEvent(live);
            }

            if (SystemDocumentLive(payload, audience) is { } document)
            {
                onEvent(document);
            }
        });
        return subscription;

        bool Attach(LiveSubscription owner, SubscribeOutcome outcome, Action<RealtimeChangePayload> deliver) => outcome switch
        {
            RealtimeSubscription realtime => owner.Start(realtime, token => PumpAsync(realtime, deliver, token)),
            RealtimeCapacityExceeded exceeded => SkipTopic(exceeded),
        };
    }

    public static DashboardLiveEvent? SystemDocumentLive(RealtimeChangePayload payload, LiveAudience audience)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(audience);
        return audience.IsPlatformOwner && audience.ProjectId is { } project && PlatformIdentity.IsPlatformProject(project)
            ? new DashboardLiveEvent(DocumentKind(payload.EventType), project, PlatformIdentity.SystemDatabaseName, payload.Collection)
            : null;
    }

    public static DashboardLiveEvent? SystemLive(RealtimeChangePayload payload, LiveAudience audience)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!DashboardSystemCollections.Contains(payload.Collection) || payload.SystemScope is not { } scope)
        {
            return null;
        }

        var live = new DashboardLiveEvent(DashboardLiveKinds.SystemChange, scope.ProjectId, null, payload.Collection, scope.OwnerId);
        return scope.Global || audience.Accepts(live) ? live : null;
    }

    private bool SkipTopic(RealtimeCapacityExceeded exceeded)
    {
        LogCapacity(logger, exceeded.MaxSubscribers);
        return false;
    }

    private async Task PumpAsync(
        RealtimeSubscription realtime,
        Action<RealtimeChangePayload> deliver,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var payload in realtime.Reader.ReadAllAsync(cancellationToken))
            {
                deliver(payload);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogPumpFailed(logger, ex);
        }
    }

    private static string DocumentKind(string eventType) =>
        string.Equals(eventType, RealtimeEventTypes.Insert, StringComparison.Ordinal) ? DashboardLiveKinds.DocumentInsert
        : string.Equals(eventType, RealtimeEventTypes.Delete, StringComparison.Ordinal) ? DashboardLiveKinds.DocumentDelete
        : DashboardLiveKinds.DocumentUpdate;

    private static DashboardLiveEvent? ToLive(PlatformEvent platformEvent) => platformEvent switch
    {
        FileUploadedEvent uploaded => new DashboardLiveEvent(DashboardLiveKinds.FileUploaded, uploaded.ProjectId, null, uploaded.Bucket),
        FileDeletedEvent deleted => new DashboardLiveEvent(DashboardLiveKinds.FileDeleted, deleted.ProjectId, null, deleted.Bucket),
        BackupCompletedEvent backup => new DashboardLiveEvent(DashboardLiveKinds.BackupCompleted, backup.ProjectId, backup.DatabaseId, null),
        BackupFailedEvent failed => new DashboardLiveEvent(PlatformEventBus.EventName(failed), failed.ProjectId, failed.DatabaseId, null),
        BackupRestoredEvent restored => new DashboardLiveEvent(PlatformEventBus.EventName(restored), restored.ProjectId, restored.DatabaseId, null),
        BackupDeletedEvent removed => new DashboardLiveEvent(PlatformEventBus.EventName(removed), removed.ProjectId, removed.DatabaseId, null),
        BillingUpdatedEvent billing => new DashboardLiveEvent(DashboardLiveKinds.BillingUpdated, null, null, null, billing.UserId),
        DatabaseDeletedEvent database => new DashboardLiveEvent(DashboardLiveKinds.DatabaseDeleted, database.ProjectId, database.DatabaseId, null),
        ProjectDeletedEvent project => new DashboardLiveEvent(DashboardLiveKinds.ProjectDeleted, project.ProjectId, null, null),
    };

    [LoggerMessage(EventId = 7301, Level = LogLevel.Warning, Message = "Dashboard live feed skipped a realtime topic because {MaxSubscribers} subscribers are active")]
    private static partial void LogCapacity(ILogger logger, int maxSubscribers);

    [LoggerMessage(EventId = 7302, Level = LogLevel.Warning, Message = "Dashboard live feed pump stopped")]
    private static partial void LogPumpFailed(ILogger logger, Exception exception);

    public sealed record LiveAudience(string? ProjectId, string? UserId, bool IsPlatformOwner = false)
    {
        public bool Accepts(DashboardLiveEvent live)
        {
            ArgumentNullException.ThrowIfNull(live);
            var projectMatch = live.ProjectId is { } project && ProjectId is { } scope && string.Equals(project, scope, StringComparison.Ordinal);
            var ownerMatch = live.OwnerId is { } owner && UserId is { } user && string.Equals(owner, user, StringComparison.Ordinal);
            return projectMatch || ownerMatch;
        }
    }

    private sealed class LiveSubscription : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private readonly List<IDisposable> _resources = [];
        private bool _disposed;

        public void Add(IDisposable resource)
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    _resources.Add(resource);
                    return;
                }
            }

            resource.Dispose();
        }

        public bool Start(RealtimeSubscription realtime, Func<CancellationToken, Task> pump)
        {
            Add(realtime);
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _ = pump(_cancellation.Token);
                return true;
            }
        }

        public void Dispose()
        {
            IDisposable[] resources;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                resources = [.. _resources];
                _resources.Clear();
            }

            _cancellation.Cancel();
            foreach (var resource in resources)
            {
                resource.Dispose();
            }

            _cancellation.Dispose();
        }
    }
}
