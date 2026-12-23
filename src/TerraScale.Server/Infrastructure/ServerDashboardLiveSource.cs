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
        "tenants",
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

    private readonly Lock _systemGate = new();
    private Action<RealtimeChangePayload>[] _systemListeners = [];
    private SystemFeed? _systemFeed;

    public DashboardLiveSubscribeOutcome Subscribe(string? projectId, string userId, bool includeProjectDocuments, Action<DashboardLiveEvent> onEvent)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(onEvent);
        var scopedProject = projectId is { Length: > 0 } ? projectId : null;
        var audience = new LiveAudience(
            scopedProject,
            userId,
            scopedProject is { } pid && PlatformIdentity.IsPlatformProject(pid) && platformBootstrap.IsPlatformOwner(userId));
        var subscription = new LiveSubscription();
        var system = ListenSystem(payload =>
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
        var refused = system switch
        {
            SystemListener listener => Keep(subscription, listener),
            RealtimeCapacityExceeded exceeded => Refuse(exceeded, "system"),
        };
        if (refused is null && includeProjectDocuments && audience.ProjectId is { } project)
        {
            refused = hub.SubscribeProject(project, new RealtimeSubscriberIdentity(null, CallerKey(userId), Dashboard: true)) switch
            {
                RealtimeSubscription realtime => Pump(subscription, realtime, payload =>
                    onEvent(new DashboardLiveEvent(DocumentKind(payload.EventType), project, payload.Database, payload.Collection))),
                RealtimeCapacityExceeded exceeded => Refuse(exceeded, "project"),
            };
        }

        if (refused is { } refusal)
        {
            subscription.Dispose();
            return refusal;
        }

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
        return subscription;
    }

    public static string CallerKey(string userId) => $"u:{userId}";

    private static DashboardLiveRefused? Keep(LiveSubscription owner, IDisposable resource)
    {
        owner.Add(resource);
        return null;
    }

    private DashboardLiveRefused? Pump(LiveSubscription owner, RealtimeSubscription realtime, Action<RealtimeChangePayload> deliver)
    {
        owner.Start(realtime, token => PumpAsync(realtime, deliver, token));
        return null;
    }

    private DashboardLiveRefused? Refuse(RealtimeCapacityExceeded exceeded, string topic)
    {
        LogCapacity(logger, topic, exceeded.Scope, exceeded.MaxSubscribers);
        return new DashboardLiveRefused(
            $"the server's limit of {exceeded.MaxSubscribers} realtime subscriptions per {exceeded.Scope} is reached");
    }

    private SystemListenOutcome ListenSystem(Action<RealtimeChangePayload> listener)
    {
        lock (_systemGate)
        {
            if (_systemFeed is null && OpenSystem() is { } refused)
            {
                return refused;
            }

            _systemListeners = [.. _systemListeners, listener];
            return new SystemListener(this, listener);
        }
    }

    private void StopListening(Action<RealtimeChangePayload> listener)
    {
        lock (_systemGate)
        {
            _systemListeners = [.. _systemListeners.Where(existing => !ReferenceEquals(existing, listener))];
            if (_systemListeners.Length == 0 && _systemFeed is { } feed)
            {
                _systemFeed = null;
                feed.Dispose();
            }
        }
    }

    private RealtimeCapacityExceeded? OpenSystem() => hub.SubscribeSystem() switch
    {
        RealtimeSubscription realtime => StartSystem(realtime),
        RealtimeCapacityExceeded exceeded => exceeded,
    };

    private RealtimeCapacityExceeded? StartSystem(RealtimeSubscription realtime)
    {
        var feed = new SystemFeed(realtime);
        _systemFeed = feed;
        _ = Task.Run(() => PumpSystemAsync(feed));
        return null;
    }

    private async Task PumpSystemAsync(SystemFeed feed)
    {
        try
        {
            await foreach (var payload in feed.Realtime.ReadChangesAsync(feed.Stopping))
            {
                foreach (var listener in Volatile.Read(ref _systemListeners))
                {
                    listener(payload);
                }
            }
        }
        catch (OperationCanceledException) when (feed.Stopped)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogPumpFailed(logger, ex);
        }

        lock (_systemGate)
        {
            if (!ReferenceEquals(_systemFeed, feed))
            {
                return;
            }

            _systemFeed = null;
            feed.Dispose();
            if (_systemListeners.Length > 0 && !hub.IsStopping)
            {
                LogSystemReopened(logger, feed.Realtime.Overflowed);
                if (OpenSystem() is { } refused)
                {
                    LogCapacity(logger, "system", refused.Scope, refused.MaxSubscribers);
                }
            }
        }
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

    private async Task PumpAsync(
        RealtimeSubscription realtime,
        Action<RealtimeChangePayload> deliver,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var payload in realtime.ReadChangesAsync(cancellationToken))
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
        UsageThresholdEvent usage => new DashboardLiveEvent(DashboardLiveKinds.BillingUpdated, null, null, null, usage.OwnerId),
        DatabaseDeletedEvent database => new DashboardLiveEvent(DashboardLiveKinds.DatabaseDeleted, database.ProjectId, database.DatabaseName, null),
        ProjectDeletedEvent project => new DashboardLiveEvent(DashboardLiveKinds.ProjectDeleted, project.ProjectId, null, null),
    };

    [LoggerMessage(EventId = 7301, Level = LogLevel.Warning, Message = "Dashboard live feed could not subscribe to the {Topic} topic: the limit of {MaxSubscribers} realtime subscribers per {Scope} is reached")]
    private static partial void LogCapacity(ILogger logger, string topic, string scope, int maxSubscribers);

    [LoggerMessage(EventId = 7302, Level = LogLevel.Warning, Message = "Dashboard live feed pump stopped")]
    private static partial void LogPumpFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7303, Level = LogLevel.Warning, Message = "Dashboard shared system feed closed by the realtime hub (overflowed: {Overflowed}); reopening it for the remaining dashboard streams")]
    private static partial void LogSystemReopened(ILogger logger, bool overflowed);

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

    private sealed class SystemListener(ServerDashboardLiveSource owner, Action<RealtimeChangePayload> listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.StopListening(listener);
            }
        }
    }

    private sealed class SystemFeed(RealtimeSubscription realtime) : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();

        public RealtimeSubscription Realtime { get; } = realtime;

        public CancellationToken Stopping => _stop.Token;

        public bool Stopped => _stop.IsCancellationRequested;

        public void Dispose()
        {
            _stop.Cancel();
            Realtime.Dispose();
            _stop.Dispose();
        }
    }

    private readonly union SystemListenOutcome(SystemListener, RealtimeCapacityExceeded);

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
