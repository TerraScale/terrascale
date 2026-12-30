using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Abuse;

internal static class AppAbuseAccess
{
    internal static async ValueTask<OwnerSessionOutcome> AuthorizeOwnerAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var owner = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, context, PlatformIdentity.ProjectId, cancellationToken).ConfigureAwait(false);
        return owner switch
        {
            OwnerSessionGranted granted => granted,
            AccessDenied { StatusCode: StatusCodes.Status401Unauthorized } unauthorized => unauthorized,
            AccessDenied { StatusCode: StatusCodes.Status500InternalServerError } error => error,
            AccessDenied => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("platform_owner_only", "Only the verified platform owner can manage app suspensions.")),
        };
    }
}

public sealed class ListAppSuspensionsAdminEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    AppSuspensionStore? suspensions = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/admin/apps/suspensions");
        AuthenticateInHandler();
        Tags("Admin");
        Summary("List app suspensions");
        Description("Lists all active app and project-wide suspensions. Requires the verified platform owner's user session.");
        Produces<AppSuspensionListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (suspensions is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var access = await AppAbuseAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await suspensions.ListAllAsync(cancellationToken).ConfigureAwait(false) switch
            {
                AppSuspensionListResponse list => Results.Json(list, ServerJson.Options),
                AppSuspensionStorageError error => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", error.Message),
            },
        };
    }
}

public sealed class SuspendProjectAppsAdminEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    AuditStore audit,
    AppSuspensionStore? suspensions = null) : Endpoint<SuspendAppRequest, IResult>
{
    public override void Configure()
    {
        Put("/admin/projects/{projectId}/apps/suspension");
        AuthenticateInHandler();
        Tags("Admin");
        Summary("Suspend all apps in a project");
        Description("Suspends all hosted apps belonging to a project without deleting data. Requires the verified platform owner's user session and a reason.");
        Produces<AppSuspensionInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(SuspendAppRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (suspensions is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await AppAbuseAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await ApplyAsync(suspensions, granted, projectId, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ApplyAsync(
        AppSuspensionStore store,
        OwnerSessionGranted granted,
        string projectId,
        SuspendAppRequest? request,
        CancellationToken cancellationToken)
    {
        if (await systemStore.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is not ProjectInfo)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", "Project not found.");
        }

        var outcome = await store.SuspendProjectAsync(projectId, request?.Reason, granted.User.UserId, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppSuspensionInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, ServerJson.Options),
                PlatformIdentity.ProjectId,
                AppAbuseAuditActions.ProjectAppsSuspended,
                AppAbuseAuditTargets.Project,
                projectId,
                AuditStore.Details(("scope", info.Scope), ("reason", info.Reason))).ConfigureAwait(false),
            AppSuspensionNotFound notFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", notFound.Message),
            AppSuspensionInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppSuspensionStorageError storage => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", storage.Message),
        };
    }
}

public sealed class ResumeProjectAppsAdminEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    AuditStore audit,
    AppSuspensionStore? suspensions = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/admin/projects/{projectId}/apps/suspension");
        AuthenticateInHandler();
        Tags("Admin");
        Summary("Resume all apps in a project");
        Description("Lifts a project-wide app suspension so its apps resume serving. Requires the verified platform owner's user session.");
        Produces<ResumedAppResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (suspensions is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await AppAbuseAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await ApplyAsync(suspensions, projectId, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ApplyAsync(AppSuspensionStore store, string projectId, CancellationToken cancellationToken)
    {
        var outcome = await store.ResumeProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppSuspensionCleared => await audit.RecordedAsync(
                HttpContext,
                Results.Json(new ResumedAppResponse(projectId, AppSuspensionScopes.Project, null), ServerJson.Options),
                PlatformIdentity.ProjectId,
                AppAbuseAuditActions.ProjectAppsResumed,
                AppAbuseAuditTargets.Project,
                projectId,
                AuditStore.Details(("scope", AppSuspensionScopes.Project))).ConfigureAwait(false),
            AppSuspensionNotFound notFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", notFound.Message),
            AppSuspensionInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppSuspensionStorageError storage => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", storage.Message),
        };
    }
}

public sealed class SuspendAppAdminEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    AuditStore audit,
    AppSuspensionStore? suspensions = null) : Endpoint<SuspendAppRequest, IResult>
{
    public override void Configure()
    {
        Put("/admin/projects/{projectId}/apps/{app}/suspension");
        AuthenticateInHandler();
        Tags("Admin");
        Summary("Suspend one hosted app");
        Description("Suspends a single hosted app without deleting data. Requires the verified platform owner's user session and a reason.");
        Produces<AppSuspensionInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(SuspendAppRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (suspensions is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        var access = await AppAbuseAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await ApplyAsync(suspensions, granted, projectId, appName, request, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ApplyAsync(
        AppSuspensionStore store,
        OwnerSessionGranted granted,
        string projectId,
        string appName,
        SuspendAppRequest? request,
        CancellationToken cancellationToken)
    {
        if (await systemStore.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is not ProjectInfo)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", "Project not found.");
        }

        var key = new AppKey(projectId, appName);
        var outcome = await store.SuspendAppAsync(key, request?.Reason, granted.User.UserId, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppSuspensionInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, ServerJson.Options),
                PlatformIdentity.ProjectId,
                AppAbuseAuditActions.AppSuspended,
                AppAbuseAuditTargets.App,
                key.Id,
                AuditStore.Details(("project_id", projectId), ("app", appName), ("scope", info.Scope), ("reason", info.Reason))).ConfigureAwait(false),
            AppSuspensionNotFound notFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", notFound.Message),
            AppSuspensionInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppSuspensionStorageError storage => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", storage.Message),
        };
    }
}

public sealed class ResumeAppAdminEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    AuditStore audit,
    AppSuspensionStore? suspensions = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/admin/projects/{projectId}/apps/{app}/suspension");
        AuthenticateInHandler();
        Tags("Admin");
        Summary("Resume one hosted app");
        Description("Lifts a single-app suspension so the app resumes serving. Requires the verified platform owner's user session.");
        Produces<ResumedAppResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (suspensions is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        var access = await AppAbuseAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await ApplyAsync(suspensions, projectId, appName, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ApplyAsync(AppSuspensionStore store, string projectId, string appName, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, appName);
        var outcome = await store.ResumeAppAsync(key, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppSuspensionCleared => await audit.RecordedAsync(
                HttpContext,
                Results.Json(new ResumedAppResponse(projectId, AppSuspensionScopes.App, appName), ServerJson.Options),
                PlatformIdentity.ProjectId,
                AppAbuseAuditActions.AppResumed,
                AppAbuseAuditTargets.App,
                key.Id,
                AuditStore.Details(("project_id", projectId), ("app", appName), ("scope", AppSuspensionScopes.App))).ConfigureAwait(false),
            AppSuspensionNotFound notFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", notFound.Message),
            AppSuspensionInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppSuspensionStorageError storage => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", storage.Message),
        };
    }
}

public sealed class GetProjectAppSuspensionsEndpoint(
    RequestAuth auth,
    AppSuspensionStore? suspensions = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/suspensions");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app suspensions for a project");
        Description("Returns active project-wide and per-app suspensions and their reasons for this project. Accessible to project members or API keys with apps:read.");
        Produces<ProjectAppSuspensionsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (suspensions is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await suspensions.GetForProjectAsync(granted.Project.Id, cancellationToken).ConfigureAwait(false) switch
            {
                ProjectAppSuspensionsResponse response => Results.Json(response, ServerJson.Options),
                AppSuspensionStorageError error => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", error.Message),
            },
        };
    }
}
