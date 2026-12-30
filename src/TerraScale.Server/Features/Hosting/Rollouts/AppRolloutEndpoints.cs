using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public sealed class GetAppRolloutEndpoint(RequestAuth auth, AppRolloutService? rollouts = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/rollout");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app rollout status");
        Description("Returns the active gradual rollout and automatic rollback guard status for an app.");
        Produces<HostedAppRolloutStatus>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await GetAsync(rollouts, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> GetAsync(AppRolloutService service, string projectId, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.GetRolloutStatusAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            HostedAppRolloutStatus status => Results.Json(status, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class StartAppRolloutEndpoint(
    RequestAuth auth,
    FleetKeyAccess fleet,
    AuditStore audit,
    AppRolloutService? rollouts = null,
    AppRolloutStore? store = null,
    IRolloutPeerStatsClient? peerStats = null)
    : Endpoint<StartAppRolloutRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/rollout");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Start gradual rollout");
        Description("Starts a sticky gradual rollout sending a percentage of visitors to a candidate release.");
        Produces<HostedAppRolloutStatus>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status410Gone);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(StartAppRolloutRequest request, CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, DatabaseAccess.RouteValue(HttpContext, "app"), cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await StartAsync(rollouts, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> StartAsync(
        AppRolloutService service,
        string projectId,
        StartAppRolloutRequest request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var baseline = await SampleBaselineAsync(key, request.AutoRollback, cancellationToken).ConfigureAwait(false);
        return await service.StartRolloutAsync(key, request, baseline, cancellationToken).ConfigureAwait(false) switch
        {
            HostedAppRolloutStatus status => await audit.RecordedAsync(
                HttpContext,
                Results.Json(status, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.RolloutStarted,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(
                    ("candidate_version", status.Rollout?.CandidateVersion),
                    ("percentage", status.Rollout?.Percentage.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    private async ValueTask<AppWindowSample?> SampleBaselineAsync(
        AppKey key,
        AppAutoRollbackConfig? config,
        CancellationToken cancellationToken)
    {
        if (config is not { Enabled: true } || store is null || peerStats is null)
        {
            return null;
        }

        var current = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (current is not AppRolloutRecord record)
        {
            return null;
        }

        var window = Math.Clamp(config.WindowSeconds ?? AppRolloutLimits.DefaultWindowSeconds, AppRolloutLimits.MinWindowSeconds, AppRolloutLimits.MaxWindowSeconds);
        var cluster = await peerStats.GatherAsync(key, record.Version, record.Version, window, cancellationToken).ConfigureAwait(false);
        return cluster.Baseline;
    }
}

public sealed class UpdateAppRolloutEndpoint(RequestAuth auth, FleetKeyAccess fleet, AuditStore audit, AppRolloutService? rollouts = null)
    : Endpoint<UpdateAppRolloutRequest, IResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/apps/{app}/rollout");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Update gradual rollout percentage");
        Description("Changes the visitor percentage of an active gradual rollout while preserving sticky assignments.");
        Produces<HostedAppRolloutStatus>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateAppRolloutRequest request, CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, DatabaseAccess.RouteValue(HttpContext, "app"), cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await UpdateAsync(rollouts, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> UpdateAsync(
        AppRolloutService service,
        string projectId,
        UpdateAppRolloutRequest request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.UpdateRolloutAsync(key, request, cancellationToken).ConfigureAwait(false) switch
        {
            HostedAppRolloutStatus status => await audit.RecordedAsync(
                HttpContext,
                Results.Json(status, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.RolloutUpdated,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(
                    ("candidate_version", status.Rollout?.CandidateVersion),
                    ("percentage", status.Rollout?.Percentage.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class FinishAppRolloutEndpoint(
    RequestAuth auth,
    FleetKeyAccess fleet,
    AuditStore audit,
    AppRolloutService? rollouts = null,
    AppRolloutStore? store = null,
    IRolloutPeerStatsClient? peerStats = null)
    : Endpoint<FinishAppRolloutRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/rollout/finish");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Finish gradual rollout");
        Description("Activates the rollout candidate for 100% of visitors and clears the rollout state.");
        Produces<HostedRolloutAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(FinishAppRolloutRequest request, CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, DatabaseAccess.RouteValue(HttpContext, "app"), cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await FinishAsync(rollouts, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> FinishAsync(
        AppRolloutService service,
        string projectId,
        FinishAppRolloutRequest? request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        AppWindowSample? baseline = null;
        if (request?.AutoRollback is { Enabled: true } cfg && store is not null && peerStats is not null)
        {
            if (await store.GetAsync(key, cancellationToken).ConfigureAwait(false) is AppRolloutRecord record)
            {
                var window = Math.Clamp(cfg.WindowSeconds ?? AppRolloutLimits.DefaultWindowSeconds, AppRolloutLimits.MinWindowSeconds, AppRolloutLimits.MaxWindowSeconds);
                var cluster = await peerStats.GatherAsync(key, record.Version, record.Version, window, cancellationToken).ConfigureAwait(false);
                baseline = cluster.Baseline;
            }
        }

        return await service.FinishRolloutAsync(key, request, baseline, cancellationToken).ConfigureAwait(false) switch
        {
            HostedRolloutAppInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.RolloutFinished,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(("version", info.Version))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class AbortAppRolloutEndpoint(RequestAuth auth, AuditStore audit, AppRolloutService? rollouts = null)
    : Endpoint<AbortAppRolloutRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/rollout/abort");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Abort gradual rollout");
        Description("Cancels an active gradual rollout and returns 100% of traffic to the baseline release.");
        Produces<HostedRolloutAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(AbortAppRolloutRequest request, CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await AbortAsync(rollouts, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> AbortAsync(
        AppRolloutService service,
        string projectId,
        AbortAppRolloutRequest? request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.AbortRolloutAsync(key, request, cancellationToken).ConfigureAwait(false) switch
        {
            HostedRolloutAppInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.RolloutAborted,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(("version", info.Version))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class GetAppAutoRollbackEndpoint(
    RequestAuth auth,
    AppRolloutService? rollouts = null,
    AppRolloutStore? store = null,
    IRolloutPeerStatsClient? peerStats = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/auto-rollback");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get automatic rollback status");
        Description("Returns the automatic rollback guard configuration, state, and live error-rate window.");
        Produces<HostedAutoRollbackStatus>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await GetAsync(rollouts, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> GetAsync(AppRolloutService service, string projectId, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        AppLiveWindowInfo? liveWindow = null;
        if (store is not null && peerStats is not null
            && await store.GetAsync(key, cancellationToken).ConfigureAwait(false) is AppRolloutRecord { RollbackGuard: { Status: AppRollbackGuardStatus.Armed } guard })
        {
            var cluster = await peerStats.GatherAsync(
                key,
                guard.TargetVersion,
                guard.PreviousVersion,
                guard.Policy.WindowSeconds,
                cancellationToken).ConfigureAwait(false);
            liveWindow = new AppLiveWindowInfo(
                guard.Policy.WindowSeconds,
                cluster.Target.Total,
                cluster.Target.Errors,
                cluster.Target.ErrorRate,
                cluster.Baseline.Total,
                cluster.Baseline.Errors,
                cluster.Baseline.ErrorRate,
                cluster.NodesReporting);
        }

        return await service.GetAutoRollbackStatusAsync(key, liveWindow, cancellationToken).ConfigureAwait(false) switch
        {
            HostedAutoRollbackStatus status => Results.Json(status, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class ArmAppAutoRollbackEndpoint(
    RequestAuth auth,
    FleetKeyAccess fleet,
    AuditStore audit,
    AppRolloutService? rollouts = null,
    AppRolloutStore? store = null,
    IRolloutPeerStatsClient? peerStats = null)
    : Endpoint<ArmAutoRollbackRequest, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/apps/{app}/auto-rollback");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Arm automatic rollback");
        Description("Arms automatic rollback for the active release or active gradual rollout.");
        Produces<HostedAutoRollbackStatus>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(ArmAutoRollbackRequest request, CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await ArmAsync(rollouts, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ArmAsync(
        AppRolloutService service,
        string projectId,
        ArmAutoRollbackRequest request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        AppWindowSample? baseline = null;
        if (store is not null && peerStats is not null
            && await store.GetAsync(key, cancellationToken).ConfigureAwait(false) is AppRolloutRecord record)
        {
            var prev = request.PreviousVersion
                ?? (record.Rollout is { } r && string.Equals(r.BaselineVersion, record.Version, StringComparison.Ordinal)
                    ? record.Version
                    : record.Releases.ElementAtOrDefault(1)?.Version);
            if (prev is not null)
            {
                var window = Math.Clamp(request.Policy?.WindowSeconds ?? AppRolloutLimits.DefaultWindowSeconds, AppRolloutLimits.MinWindowSeconds, AppRolloutLimits.MaxWindowSeconds);
                var cluster = await peerStats.GatherAsync(key, record.Version, prev, window, cancellationToken).ConfigureAwait(false);
                baseline = cluster.Baseline;
            }
        }

        return await service.ArmAutoRollbackAsync(key, request, baseline, cancellationToken).ConfigureAwait(false) switch
        {
            HostedAutoRollbackStatus status => await audit.RecordedAsync(
                HttpContext,
                Results.Json(status, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.AutoRollbackConfigured,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(("status", status.RollbackGuard?.Status), ("target_version", status.RollbackGuard?.TargetVersion))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class DisarmAppAutoRollbackEndpoint(RequestAuth auth, AuditStore audit, AppRolloutService? rollouts = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/apps/{app}/auto-rollback");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Disarm automatic rollback");
        Description("Disarms an active automatic rollback guard for an app.");
        Produces<HostedAutoRollbackStatus>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (rollouts is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await DisarmAsync(rollouts, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> DisarmAsync(AppRolloutService service, string projectId, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.DisarmAutoRollbackAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            HostedAutoRollbackStatus status => await audit.RecordedAsync(
                HttpContext,
                Results.Json(status, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.AutoRollbackConfigured,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(("status", "disarmed"))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
