using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed class GetAppErrorAlertsEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppErrorAlertRuleStore? rules = null) : EndpointWithoutRequest<IResult>
{
    public new const string Route = "/projects/{projectId}/apps/{app}/error-alerts";

    public override void Configure()
    {
        Get(Route);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app error alert rules");
        Description("Returns error tracker alert configuration for new issues, regressions, and spikes (off by default until enabled). Requires Viewer, or apps:read or metrics:read for API keys.");
        Produces<AppErrorAlertRuleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || rules is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await GetAsync(granted.Project.Id, releases, rules, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> GetAsync(
        string projectId,
        AppReleaseStore releaseStore,
        AppErrorAlertRuleStore ruleStore,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        return await ruleStore.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppErrorAlertRule rule => Results.Json(rule.ToResponse(), ServerJson.Options),
            AppErrorStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class PutAppErrorAlertsEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    AppErrorAlertRuleStore? rules = null) : Endpoint<PutAppErrorAlertRuleRequest, IResult>
{
    public override void Configure()
    {
        Put(GetAppErrorAlertsEndpoint.Route);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Configure app error alert rules");
        Description("Configures error tracker alerts for new issues, regressions, and error spikes delivered via e-mail and webhooks. Replicated across servers and removed with the app. Requires Admin, or apps:deploy for API keys.");
        Produces<AppErrorAlertRuleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(PutAppErrorAlertRuleRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || rules is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await SaveAsync(granted.Project.Id, request, releases, rules, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> SaveAsync(
        string projectId,
        PutAppErrorAlertRuleRequest request,
        AppReleaseStore releaseStore,
        AppErrorAlertRuleStore ruleStore,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        if (request.Validate() is { } validationError)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_alert_rule", validationError);
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        var actor = await AppErrorEndpointSupport.ActorAsync(HttpContext, auth, cancellationToken).ConfigureAwait(false);
        return await ruleStore.SaveAsync(key, request, actor, cancellationToken).ConfigureAwait(false) switch
        {
            AppErrorAlertRule saved => await audit.RecordedAsync(
                HttpContext,
                Results.Json(saved.ToResponse(), ServerJson.Options),
                key.ProjectId,
                "app_error_alert.updated",
                "app_error_alert",
                key.Name,
                AuditStore.Details(
                    ("enabled", saved.Enabled ? "true" : "false"),
                    ("new_issue_enabled", saved.NewIssueEnabled ? "true" : "false"),
                    ("regression_enabled", saved.RegressionEnabled ? "true" : "false"),
                    ("spike_enabled", saved.SpikeEnabled ? "true" : "false"),
                    ("spike_threshold", saved.SpikeThreshold.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false),
            AppErrorStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}
