using TerraScale.Endpoints;
using TerraScale.Server.Features.Hosting.GitHub;
using TerraScale.Server.Features.Hosting.Secrets;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rollouts;

internal static class AppRolloutAuditActions
{
    internal const string PreviewCreated = "app.preview_created";
    internal const string PreviewPromoted = "app.preview_promoted";
    internal const string PreviewDeleted = "app.preview_deleted";
    internal const string RolloutStarted = "app.rollout_started";
    internal const string RolloutUpdated = "app.rollout_updated";
    internal const string RolloutFinished = "app.rollout_finished";
    internal const string RolloutAborted = "app.rollout_aborted";
    internal const string AutoRollbackConfigured = "app.auto_rollback_configured";
}

public sealed class ListAppPreviewsEndpoint(RequestAuth auth, AppRolloutService? rollouts = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/previews");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app previews");
        Description("Lists active unexpired preview releases for an app.");
        Produces<HostedPreviewList>(StatusCodes.Status200OK);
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
            AuthorizedProjectAccess granted => await ListAsync(rollouts, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ListAsync(AppRolloutService service, string projectId, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.ListPreviewsAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            HostedPreviewList list => Results.Json(list, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class CreateAppPreviewEndpoint(RequestAuth auth, FleetKeyAccess fleet, AuditStore audit, SystemStore system, AppRolloutService? rollouts = null)
    : Endpoint<CreateAppPreviewRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/previews");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Create app preview");
        Description("Creates an isolated preview URL for a release without activating it. Choose empty, copy or live for databases. Buckets stay live unless overridden. Previews expire after seven days and never run crons or queues.");
        Produces<HostedPreviewInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreateAppPreviewRequest request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess when (request.Key is not null || GitHubTrustStore.PreviewFor(HttpContext) is not null)
                && fleet.CheckPreviewUpgrade(HttpContext) is { } upgrading => upgrading,
            AuthorizedProjectAccess granted => await CreateAsync(rollouts, granted.Project, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> CreateAsync(
        AppRolloutService service,
        ProjectInfo project,
        CreateAppPreviewRequest request,
        CancellationToken cancellationToken)
    {
        var projectId = project.Id;
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var policy = await auth.ResolveCallerAsync(HttpContext, cancellationToken) switch
        {
            AuthenticatedUser => "fallback",
            AuthenticatedApiKey api when api.Scopes.HasFlag(ApiKeyScopes.AppsDeploy) => "fallback",
            AuthenticatedApiKey or UnauthorizedCaller or null => "preview",
        };
        if (GitHubTrustStore.PreviewFor(HttpContext) is { } grant)
        {
            if (request.Key != grant.Key || request.DatabaseOverrides is not null || request.BucketOverrides is not null)
            {
                return RequestAuth.ErrorResult(403, "preview_key", "Use the assigned preview key without binding overrides.");
            }
            policy = grant.Secrets;
            request = request with { Data = grant.Data };
        }
        var canCopy = request.Key is not null && request.Data is null or "copy" &&
            await PreviewRights.CanCopyAsync(auth, HttpContext, project, cancellationToken);
        if (await UnfinishedForkAsync(projectId, request.DatabaseOverrides, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (request.RequiredSecrets is { Count: > 0 } required)
        {
            if (required.Count > AppSecretLimits.MaxPerApp || required.Any(name => !AppSecretNames.IsValid(name)))
            {
                return AppEndpointSupport.Error(HostingError.Invalid("Check the required secret names."));
            }
            var secrets = HttpContext.RequestServices.GetRequiredService<AppSecretStore>();
            var previewKey = key with { Preview = new AppPreviewScope("preflight", "preview") };
            foreach (var name in required.Distinct(StringComparer.Ordinal))
            {
                var metadata = await secrets.GetMetadataAsync(policy == "production" ? key : previewKey, name, cancellationToken);
                if (policy == "fallback" && metadata is HostingError { Status: 404 })
                {
                    metadata = await secrets.GetMetadataAsync(key, name, cancellationToken);
                }
                if (metadata is HostingError error)
                {
                    return error.Status == 404
                        ? RequestAuth.ErrorResult(409, "missing_secret", policy == "preview"
                            ? $"{name} has no preview value. Run ts secrets set {name} --preview."
                            : $"Run ts secrets set {name}.")
                        : AppEndpointSupport.Error(error);
                }
            }
        }
        return await service.CreatePreviewAsync(key, request, canCopy, policy, cancellationToken).ConfigureAwait(false) switch
        {
            HostedPreviewInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.PreviewCreated,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(("version", info.Version), ("short_version", info.ShortVersion))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
            null => AppEndpointSupport.Error(HostingError.Storage()),
        };
    }

    private async ValueTask<IResult?> UnfinishedForkAsync(
        string projectId,
        IReadOnlyDictionary<string, string>? overrides,
        CancellationToken cancellationToken)
    {
        foreach (var name in (overrides?.Values ?? []).Select(static value => value?.Trim() ?? "").Where(static name => name.StartsWith("fork_", StringComparison.Ordinal)))
        {
            var lookup = await system.GetDatabaseByNameAsync(projectId, name, cancellationToken).ConfigureAwait(false);
            IResult? refused = lookup switch
            {
                DatabaseInfo db when !DatabaseReadiness.IsReady(db) => DatabaseReadiness.Conflict(),
                SystemStorageError => AppEndpointSupport.Error(HostingError.Storage()),
                DatabaseInfo or SystemNotFound => null,
            };
            if (refused is not null)
            {
                return refused;
            }
        }

        return null;
    }
}

public sealed class GetAppPreviewEndpoint(RequestAuth auth, AppRolloutService? rollouts = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/previews/{version}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app preview");
        Description("Returns an active unexpired preview release by full or short version.");
        Produces<HostedPreviewInfo>(StatusCodes.Status200OK);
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
        var version = DatabaseAccess.RouteValue(HttpContext, "version");
        return await service.GetPreviewAsync(key, version, cancellationToken).ConfigureAwait(false) switch
        {
            HostedPreviewInfo info => Results.Json(info, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class PromoteAppPreviewEndpoint(
    RequestAuth auth,
    FleetKeyAccess fleet,
    AuditStore audit,
    AppRolloutService? rollouts = null,
    AppRolloutStore? store = null,
    IRolloutPeerStatsClient? peerStats = null)
    : Endpoint<PromoteAppPreviewRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/previews/{version}/promote");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Promote app preview");
        Description("Activates the exact preview release as the live release using its original live manifest bindings.");
        Produces<HostedRolloutAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status410Gone);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(PromoteAppPreviewRequest request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess granted => await PromoteAsync(rollouts, granted.Project.Id, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> PromoteAsync(
        AppRolloutService service,
        string projectId,
        PromoteAppPreviewRequest? request,
        CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var version = DatabaseAccess.RouteValue(HttpContext, "version");
        var baseline = await SampleCurrentBaselineAsync(key, request?.AutoRollback, cancellationToken).ConfigureAwait(false);
        return await service.PromotePreviewAsync(key, version, request, baseline, cancellationToken).ConfigureAwait(false) switch
        {
            HostedRolloutAppInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.PreviewPromoted,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(("version", info.Version))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    private async ValueTask<AppWindowSample?> SampleCurrentBaselineAsync(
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

public sealed class DeleteAppPreviewEndpoint(RequestAuth auth, AuditStore audit, AppRolloutService? rollouts = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/apps/{app}/previews/{version}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete app preview");
        Description("Deletes a preview release before its 7-day expiry.");
        Produces<DeletedAppPreviewResponse>(StatusCodes.Status200OK);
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
            AuthorizedProjectAccess granted => await DeleteAsync(rollouts, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> DeleteAsync(AppRolloutService service, string projectId, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var version = DatabaseAccess.RouteValue(HttpContext, "version");
        return await service.DeletePreviewAsync(key, version, cancellationToken).ConfigureAwait(false) switch
        {
            DeletedAppPreviewResponse deleted => await audit.RecordedAsync(
                HttpContext,
                Results.Json(deleted, HostingJson.Options),
                key.ProjectId,
                AppRolloutAuditActions.PreviewDeleted,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(("version", deleted.Version))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
