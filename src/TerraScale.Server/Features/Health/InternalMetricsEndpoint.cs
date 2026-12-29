using System.Diagnostics;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using TerraScale.Ui.Runtime;
using TerraScale.Endpoints;
using TerraScale.Functions.Hosting;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Features.Memory;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Health;

public sealed class InternalMetricsEndpoint(
    ServerConfig config,
    TimeProvider timeProvider,
    IServiceProvider services) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/metrics");
        AuthenticateInHandler();
        Tags("Health");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<SaturationReport>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (!Authorized())
        {
            return RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Peer or console credentials are required.");
        }

        if (services.GetService<ObjectStoreHealthProbe>() is { IsEnabled: true } objectStorage)
        {
            await objectStorage.CheckAsync(cancellationToken);
        }

        var uploads = services.GetRequiredService<ObjectUploadBudget>().Usage;
        var report = new SaturationReport(
            config.Region,
            config.Node,
            timeProvider.GetUtcNow(),
            ProcessStats(),
            ReadinessProbe.FreeSpace(config.DataDirectory) is { } disk
                ? new DiskSaturation(disk.AvailableBytes, disk.TotalBytes, ReadinessProbe.MinFreeBytes)
                : null,
            RealtimeStats(),
            WebhookStats(),
            AnalyticsStats(),
            ReplicationStats(),
            await TieringStatsAsync(cancellationToken),
            ObjectStorageStats() with { CustomerUploadBytes = uploads.CustomerBytes, CustomerUploadPuts = uploads.CustomerPuts },
            EngineStats(),
            MailStats(),
            StreamStats(),
            AuthGuessStats(),
            new ObjectUploadSaturation(
                uploads.WindowBytes,
                uploads.BudgetBytes,
                uploads.WindowPuts,
                uploads.BudgetPuts,
                uploads.Exhausted,
                uploads.RefusedTotal))
        {
            Functions = FunctionsRegistration.Health(services),
            FunctionsCapacity = FunctionCapacityRegistration.Report(services),
            FunctionsUsage = services.GetService<TerraScale.Server.Features.Functions.FunctionAbuseControl>()?.Report(),
            Channels = services.GetService<TerraScale.Server.Features.Channels.ChannelHub>()?.GetSaturation(),
        };
        return Results.Json(report, ServerJson.Options, statusCode: StatusCodes.Status200OK);
    }

    private bool Authorized()
    {
        if (services.GetService<PeerAuth>() is { } peerAuth && peerAuth.Verify(HttpContext) is PeerAuthorized)
        {
            return true;
        }

        return services.GetService<DashboardOptions>() is { } dashboard && dashboard.IsConsoleInternal(HttpContext);
    }

    private ProcessSaturation ProcessStats()
    {
        using var process = Process.GetCurrentProcess();
        var resident = ProcessMemory.Read();
        return new ProcessSaturation(
            process.WorkingSet64,
            GC.GetTotalMemory(false),
            ThreadPool.ThreadCount,
            ThreadPool.PendingWorkItemCount,
            (timeProvider.GetUtcNow() - new DateTimeOffset(process.StartTime.ToUniversalTime())).TotalSeconds)
        {
            AnonymousBytes = resident.AnonymousBytes,
            MappedFileBytes = resident.MappedFileBytes,
            GcCommittedBytes = GC.GetGCMemoryInfo().TotalCommittedBytes,
        };
    }

    private RealtimeSaturation? RealtimeStats() =>
        services.GetService<ChangeStreamHub>() is { } hub
            ? new RealtimeSaturation(
                hub.ActiveSubscribers,
                hub.TopicCount,
                hub.DispatchQueueDepth,
                hub.Config.DispatchQueueCapacity,
                hub.DroppedBatches,
                hub.Rejected,
                hub.IsStopping)
            : null;

    private WebhookSaturation? WebhookStats()
    {
        if (services.GetService<WebhookDispatcher>() is not { } dispatcher)
        {
            return null;
        }

        var bridge = services.GetService<WebhookEventBridge>();
        var hold = services.GetService<WebhookTakeover>()?.Hold() ?? new WebhookSettleHold(false, null, null);
        return new WebhookSaturation(
            dispatcher.InFlightCount,
            dispatcher.OpenBreakerCount,
            dispatcher.PendingDispatchCount,
            bridge?.QueuedDeliveries ?? 0,
            bridge?.DroppedCount ?? 0,
            hold.Held,
            hold.Since,
            hold.WaitingFor);
    }

    private AnalyticsSaturation? AnalyticsStats()
    {
        if (services.GetService<MetricsAggregator>() is not { } aggregator)
        {
            return null;
        }

        var worker = services.GetService<MetricsFlushWorker>();
        return new AnalyticsSaturation(
            aggregator.ActiveBuckets,
            aggregator.MaxInflightBuckets,
            aggregator.DroppedRecords,
            worker?.Flushes ?? 0,
            worker?.BillingFailures ?? 0);
    }

    private ReplicationSaturation? ReplicationStats()
    {
        if (services.GetService<PeerDiscovery>() is not { } discovery)
        {
            return null;
        }

        var peers = discovery.GetSyncStates();
        var reachable = peers.Count(static peer => peer.Reachable);
        var coordinator = services.GetService<ReplicationCoordinator>();
        var lag = services.GetService<ReplicationLatencyTracker>()?.Summary();
        return new ReplicationSaturation(
            peers.Count,
            reachable,
            coordinator?.ActiveDatabaseCount ?? 0,
            coordinator?.DroppedOutboundBatches ?? 0,
            coordinator?.DroppedStaleEpochOps ?? 0,
            coordinator?.RestoreDiscardedWrites ?? 0)
        {
            BehindMs = lag?.BehindMs,
            ApplyDelayP95Ms = lag?.DelayP95Ms,
            Regions = lag?.Regions ?? [],
            UnacknowledgedDatabases = coordinator?.UnacknowledgedDatabases ?? 0,
            RestoredCascadeChildren = DeleteUndoCounters.RestoredChildren,
            UnrestoredCascadeChildren = DeleteUndoCounters.SkippedChildren,
            SplitCascadeChildren = services.GetService<CascadeSplitReport>()?.Children ?? 0,
            SplitCascadeDatabases = services.GetService<CascadeSplitReport>()?.Databases ?? 0,
        };
    }

    private async ValueTask<TieringSaturation?> TieringStatsAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<TieredStorageService>() is not { } tiering)
        {
            return null;
        }

        var pending = await tiering.CountPendingPurgesAsync(cancellationToken);
        return new TieringSaturation(tiering.IsEnabled, pending);
    }

    private EngineSaturation EngineStats()
    {
        var diagnostics = services.GetRequiredService<DocumentEngine>().GetEngineDiagnostics();
        return new EngineSaturation(diagnostics.OpenDatabases, diagnostics.TotalDatabaseBytes, diagnostics.TotalWalBytes)
        {
            Memory = services.GetService<DatabaseMemoryGuard>()?.Status(),
        };
    }

    private MailSaturation? MailStats()
    {
        if (services.GetService<MailOutbox>() is not { } outbox)
        {
            return null;
        }

        var router = services.GetService<MailTransportRouter>();
        return new MailSaturation(
            outbox.IsConfigured,
            router?.StrategyName ?? "disabled",
            outbox.PendingCount,
            outbox.RetryingCount,
            outbox.InFlightCount,
            outbox.FailedCount,
            router?.GetProviderHealth() ?? []);
    }

    private AuthGuessSaturation? AuthGuessStats() =>
        services.GetService<AuthFailures>()?.GuessLoad is { } load ? new AuthGuessSaturation(load.Tracked, load.Capacity) : null;

    private StreamSaturation StreamStats() =>
        new(
            services.GetService<ChangeStreamHub>()?.ActiveSubscribers ?? 0,
            services.GetService<LiveRegistry>()?.ActiveStreams ?? 0);

    private ObjectStorageSaturation ObjectStorageStats()
    {
        if (services.GetService<ObjectStoreHealthProbe>() is not { } probe || !probe.IsEnabled)
        {
            return new ObjectStorageSaturation("disabled", null, null);
        }

        var status = probe.Last switch
        {
            null => new ObjectStorageSaturation("unknown", null, null),
            { } last => last switch
            {
                StorageProbeDisabled => new ObjectStorageSaturation("disabled", null, null),
                StorageProbeHealthy healthy => new ObjectStorageSaturation("healthy", healthy.LatencyMs, healthy.CheckedAt),
                StorageProbeUnhealthy unhealthy => new ObjectStorageSaturation(unhealthy.Code, null, unhealthy.CheckedAt),
            },
        };
        return status with { Operations = probe.OperationLatency };
    }
}
