using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class ListProjectPlansEndpoint(RequestAuth auth, SystemStore systemStore, BillingStore billingStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/billing/project-plans");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("List project plan overrides");
        Description("Lists all complimentary per-project plan overrides assigned by the verified platform owner. Requires the platform owner's user session.");
        Produces<ProjectPlanOverrideListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var access = await ProjectPlanAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await billingStore.ListProjectPlanOverridesAsync(cancellationToken) switch
            {
                IReadOnlyList<ProjectPlanOverrideInfo> items => Results.Json(new ProjectPlanOverrideListResponse(items), ServerJson.Options),
                BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
            },
        };
    }
}

public sealed class GetProjectPlanEndpoint(RequestAuth auth, SystemStore systemStore, BillingStore billingStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/billing/project-plans/{projectId}");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Get project plan override");
        Description("Returns a project's complimentary plan override assigned by the verified platform owner. Requires the platform owner's user session.");
        Produces<ProjectPlanOverrideInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var access = await ProjectPlanAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await billingStore.GetProjectPlanOverrideAsync(projectId, cancellationToken) switch
            {
                ProjectPlanOverrideInfo info => Results.Json(info, ServerJson.Options),
                BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", nf.Message),
                BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
            },
        };
    }
}

public sealed class SetProjectPlanEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    BillingStore billingStore,
    AuditStore audit) : Endpoint<SetProjectPlanRequest, IResult>
{
    public override void Configure()
    {
        Put("/billing/project-plans/{projectId}");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Assign plan override to project");
        Description("Assigns a complimentary plan (free, hobby, pro, enterprise, or platform) to any non-platform project without billing. The project enforces that plan's limits against its own usage. Requires the platform owner's user session.");
        Produces<ProjectPlanOverrideInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(SetProjectPlanRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        ArgumentNullException.ThrowIfNull(request);
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var access = await ProjectPlanAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await ApplyAsync(granted, projectId, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ApplyAsync(
        OwnerSessionGranted granted,
        string projectId,
        SetProjectPlanRequest request,
        CancellationToken cancellationToken)
    {
        var saved = await billingStore.SetProjectPlanOverrideAsync(projectId, request.PlanSlug, granted.User.UserId, request.Note, cancellationToken);
        return saved switch
        {
            ProjectPlanOverrideInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, ServerJson.Options),
                PlatformIdentity.ProjectId,
                AuditActions.ProjectPlanSet,
                AuditTargets.Project,
                info.ProjectId,
                AuditStore.Details(("plan_slug", info.PlanSlug), ("owner_id", info.OwnerId), ("note", info.Note))),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            ProjectPlanConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, conflict.Code, conflict.Message),
            ProjectPlanInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }
}

public sealed class ClearProjectPlanEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    BillingStore billingStore,
    AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/billing/project-plans/{projectId}");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Remove project plan override");
        Description("Removes a project's complimentary plan override so it follows its owner's account plan again. Requires the platform owner's user session.");
        Produces(StatusCodes.Status204NoContent);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var access = await ProjectPlanAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await ClearAsync(projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> ClearAsync(string projectId, CancellationToken cancellationToken)
    {
        var cleared = await billingStore.ClearProjectPlanOverrideAsync(projectId, cancellationToken);
        return cleared switch
        {
            ProjectPlanCleared { Changed: false } => Results.NoContent(),
            ProjectPlanCleared result => await audit.RecordedAsync(
                HttpContext,
                Results.NoContent(),
                PlatformIdentity.ProjectId,
                AuditActions.ProjectPlanCleared,
                AuditTargets.Project,
                projectId,
                AuditStore.Details(("owner_id", result.OwnerId))),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            ProjectPlanConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, conflict.Code, conflict.Message),
            ProjectPlanInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }
}

internal static class ProjectPlanAccess
{
    internal static async ValueTask<OwnerSessionOutcome> AuthorizeOwnerAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var owner = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, context, PlatformIdentity.ProjectId, cancellationToken);
        return owner switch
        {
            OwnerSessionGranted granted => granted,
            AccessDenied { StatusCode: StatusCodes.Status401Unauthorized } unauthorized => unauthorized,
            AccessDenied { StatusCode: StatusCodes.Status500InternalServerError } error => error,
            AccessDenied => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("platform_owner_only", "Only the verified platform owner can manage project plan overrides.")),
        };
    }
}
