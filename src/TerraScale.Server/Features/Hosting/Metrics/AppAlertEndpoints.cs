using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal static class AppAlertEndpointSupport
{
    internal const string Route = "/projects/{projectId}/apps/{app}/alerts";
    internal const string AuditActionUpdated = "app_alert.updated";
    internal const string AuditTarget = "app_alert";

    internal static string? Validate(PutAppAlertRuleRequest request) => request.Validate();

    internal static async ValueTask<string> ActorAsync(HttpContext context, RequestAuth auth, CancellationToken cancellationToken) =>
        await auth.ResolveCallerAsync(context, cancellationToken).ConfigureAwait(false) switch
        {
            AuthenticatedUser user => $"user:{user.UserId}",
            AuthenticatedApiKey apiKey => $"key:{apiKey.KeyId}",
            UnauthorizedCaller => "unknown",
        };
}

internal sealed class GetAppAlertsEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppAlertRuleStore? rules = null,
    AppAlertStateStore? states = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppAlertEndpointSupport.Route);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app alert rules");
        Description("Returns the alert rule for an app, or safe defaults when not yet configured (enabled=false, deadLetterEnabled=false, emailEnabled=true, webhookEnabled=true, errorRateLimit=0.05, p95DurationMsLimit=2000, minRequests=20, sustainedMinutes=5, recoveryMinutes=2), along with the current state per alert kind (ok, firing, recovering, unknown) from replicated alert state. Requires Viewer, or apps:read or metrics:read for API keys.");
        Produces<AppAlertRuleResponse>(StatusCodes.Status200OK);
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
        AppAlertRuleStore ruleStore,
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

        var ruleResult = await ruleStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (ruleResult is AppMetricsStorageFailure failure)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message);
        }

        var rule = ruleResult is AppAlertRule found ? found : AppAlertRule.Default(key.ProjectId, key.Name);
        var kindStates = states is not null
            ? await states.ReadKindStatesAsync(key, cancellationToken).ConfigureAwait(false)
            : null;
        return Results.Json(rule.ToResponse() with { States = kindStates }, ServerJson.Options);
    }
}

internal sealed class PutAppAlertsEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    AppAlertRuleStore? rules = null,
    AppAlertStateStore? states = null) : Endpoint<PutAppAlertRuleRequest, IResult>
{
    public override void Configure()
    {
        Put(AppAlertEndpointSupport.Route);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Configure app alert rules");
        Description("Sets alert thresholds, delivery channels (e-mail and webhook), and the enabled switch for an app. Rules replicate across servers and are removed automatically when the app is deleted. Alerts send one message on start and one on recovery, computed from cluster-merged metrics. Requires Admin, or apps:deploy for API keys.");
        Produces<AppAlertRuleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(PutAppAlertRuleRequest request, CancellationToken cancellationToken)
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
        PutAppAlertRuleRequest request,
        AppReleaseStore releaseStore,
        AppAlertRuleStore ruleStore,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        if (AppAlertEndpointSupport.Validate(request) is { } validationError)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_alert_rule", validationError);
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        var actor = await AppAlertEndpointSupport.ActorAsync(HttpContext, auth, cancellationToken).ConfigureAwait(false);
        var savedResult = await ruleStore.SaveAsync(key, request, actor, cancellationToken).ConfigureAwait(false);
        if (savedResult is AppMetricsStorageFailure failure)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message);
        }

        var saved = savedResult is AppAlertRule rule ? rule : AppAlertRule.Default(key.ProjectId, key.Name);
        var kindStates = states is not null
            ? await states.ReadKindStatesAsync(key, cancellationToken).ConfigureAwait(false)
            : null;
        return await audit.RecordedAsync(
            HttpContext,
            Results.Json(saved.ToResponse() with { States = kindStates }, ServerJson.Options),
            key.ProjectId,
            AppAlertEndpointSupport.AuditActionUpdated,
            AppAlertEndpointSupport.AuditTarget,
            key.Name,
            AuditStore.Details(
                ("enabled", saved.Enabled ? "true" : "false"),
                ("error_rate_limit", saved.ErrorRateLimit.ToString("G", CultureInfo.InvariantCulture)),
                ("p95_ms_limit", saved.P95DurationMsLimit.ToString("G", CultureInfo.InvariantCulture)),
                ("min_requests", saved.MinRequests.ToString(CultureInfo.InvariantCulture)),
                ("sustained_minutes", saved.SustainedMinutes.ToString(CultureInfo.InvariantCulture)),
                ("recovery_minutes", saved.RecoveryMinutes.ToString(CultureInfo.InvariantCulture)),
                ("dead_letter_enabled", saved.DeadLetterEnabled ? "true" : "false"),
                ("email_enabled", saved.EmailEnabled ? "true" : "false"),
                ("webhook_enabled", saved.WebhookEnabled ? "true" : "false"))).ConfigureAwait(false);
    }
}
