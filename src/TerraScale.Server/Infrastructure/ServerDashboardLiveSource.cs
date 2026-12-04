using System.Collections.Frozen;
using TerraScale.Dashboard.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Realtime;

namespace TerraScale.Server.Infrastructure;

public sealed partial class ServerDashboardLiveSource(
    ChangeStreamHub hub,
    PlatformEventBus bus,
    MetricsAggregator metrics,
    ILogger<ServerDashboardLiveSource> logger) : IDashboardLiveSource
{
    private static readonly FrozenSet<string> DashboardSystemCollections = new[]
    {
        "projects",
        "api_keys",
        "databases",
        "buckets",
        "objects",
        "oauth_clients",
        "subscriptions",
        "plans",
        "webhooks",
        "webhook_deliveries",
    }.ToFrozenSet(StringComparer.Ordinal);

    public IDisposable Subscribe(string? projectId, Action<DashboardLiveEvent> onEvent)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        var scope = projectId is { Length: > 0 } ? projectId : null;
        var subscription = new LiveSubscription();
        subscription.Add(bus.Subscribe(platformEvent =>
        {
            if (ToLive(platformEvent) is { } live && Matches(live, scope))
            {
                onEvent(live);
            }
        }));
        subscription.Add(metrics.SubscribeProjectMetrics(flushed =>
        {
            if (scope is null || string.Equals(flushed, scope, StringComparison.Ordinal))
            {
                onEvent(new DashboardLiveEvent(DashboardLiveKinds.MetricsFlushed, flushed, null, null));
            }
        }));
        if (scope is not null)
        {
            _ = Attach(subscription, hub.SubscribeProject(scope), payload =>
                new DashboardLiveEvent(DocumentKind(payload.EventType), scope, payload.Database, payload.Collection));
        }

        _ = Attach(subscription, hub.SubscribeSystem(), payload =>
            DashboardSystemCollections.Contains(payload.Collection)
                ? new DashboardLiveEvent(DashboardLiveKinds.SystemChange, scope, null, payload.Collection)
                : null);
        return subscription;

        bool Attach(LiveSubscription owner, SubscribeOutcome outcome, Func<RealtimeChangePayload, DashboardLiveEvent?> map) => outcome switch
        {
            RealtimeSubscription realtime => owner.Start(realtime, token => PumpAsync(realtime, map, onEvent, token)),
            RealtimeCapacityExceeded exceeded => SkipTopic(exceeded),
        };
    }

    private bool SkipTopic(RealtimeCapacityExceeded exceeded)
    {
        LogCapacity(logger, exceeded.MaxSubscribers);
        return false;
    }

    private async Task PumpAsync(
        RealtimeSubscription realtime,
        Func<RealtimeChangePayload, DashboardLiveEvent?> map,
        Action<DashboardLiveEvent> onEvent,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var payload in realtime.Reader.ReadAllAsync(cancellationToken))
            {
                if (map(payload) is { } live)
                {
                    onEvent(live);
                }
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
        BillingUpdatedEvent => new DashboardLiveEvent(DashboardLiveKinds.BillingUpdated, null, null, null),
        DatabaseDeletedEvent database => new DashboardLiveEvent(DashboardLiveKinds.DatabaseDeleted, database.ProjectId, database.DatabaseId, null),
        ProjectDeletedEvent project => new DashboardLiveEvent(DashboardLiveKinds.ProjectDeleted, project.ProjectId, null, null),
    };

    private static bool Matches(DashboardLiveEvent live, string? scope) =>
        scope is null || live.ProjectId is null || string.Equals(live.ProjectId, scope, StringComparison.Ordinal);

    [LoggerMessage(EventId = 7301, Level = LogLevel.Warning, Message = "Dashboard live feed skipped a realtime topic because {MaxSubscribers} subscribers are active")]
    private static partial void LogCapacity(ILogger logger, int maxSubscribers);

    [LoggerMessage(EventId = 7302, Level = LogLevel.Warning, Message = "Dashboard live feed pump stopped")]
    private static partial void LogPumpFailed(ILogger logger, Exception exception);

    private sealed class LiveSubscription : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private readonly List<IDisposable> _resources = [];
        private bool _disposed;

        private readonly List<Task> _pumps = [];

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

                _pumps.Add(pump(_cancellation.Token));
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
                _pumps.Clear();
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
