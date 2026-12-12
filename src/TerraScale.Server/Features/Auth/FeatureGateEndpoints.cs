using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ListFeaturesEndpoint(FeatureGateAccess access, FeatureGateStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/auth/features");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("List project feature gates");
        Description("Lists defaults and tenant overrides for an owner or admin session. The reserved platform project requires its owner.");
        Produces<FeatureList>();
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var outcome = await access.AuthorizeAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            AuthorizedProjectAccess granted => await store.ListAsync(granted.Project.Id, cancellationToken) switch
            {
                FeatureList list => Results.Json(list, ServerJson.Options),
                SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            },
        };
    }
}

public sealed class EvaluateFeatureEndpoint(FeatureGateAccess access, FeatureGateStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/auth/features/{key}");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Evaluate a feature gate");
        Description("Resolves a tenant override, then the project default. Missing gates are disabled in customer projects and enabled for built-in platform features. Requires a read API key or a project viewer or higher. The reserved platform project requires its owner.");
        QueryParameter("tenantId", "Optional tenant ID supplied by your trusted application backend.");
        Produces<FeatureDecision>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var key = AuthHttp.RouteValue(HttpContext, "key");
        var tenantId = FeatureGateHttp.QueryTenant(HttpContext.Request);
        var outcome = await access.AuthorizeAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            AuthorizedProjectAccess candidate when FeatureGateStore.Validate(candidate.Project.Id, key, tenantId) is { } invalid => FeatureGateHttp.Invalid(invalid.Message),
            AuthorizedProjectAccess granted => await store.EvaluateAsync(granted.Project.Id, key, tenantId, cancellationToken) switch
            {
                FeatureDecision decision => Results.Json(decision, ServerJson.Options),
                SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            },
        };
    }
}

public sealed class SetFeatureEndpoint(FeatureGateAccess access, FeatureGateStore store, AuditStore audit) : Endpoint<SetFeatureRequest, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/auth/features/{key}");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Set a feature gate");
        Description("Sets the project default or a single tenant override. Create the default before adding overrides. Requires an owner or admin session. The reserved platform project requires its owner.");
        Produces(StatusCodes.Status204NoContent);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(SetFeatureRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return FeatureGateHttp.ChangeAsync(HttpContext, access, store, audit, request, cancellationToken);
    }
}

public sealed class DeleteFeatureEndpoint(FeatureGateAccess access, FeatureGateStore store, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/auth/features/{key}");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Remove a feature gate or tenant override");
        Description("Removes a single override when tenantId is provided. Omitting it removes the entire feature. Requires an owner or admin session. The reserved platform project requires its owner.");
        QueryParameter("tenantId", "Optional tenant ID whose override should be removed.");
        Produces(StatusCodes.Status204NoContent);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        FeatureGateHttp.ChangeAsync(HttpContext, access, store, audit, null, cancellationToken);
}

public sealed class FeatureGateAccess(RequestAuth auth, SystemStore systemStore)
{
    public async ValueTask<ProjectAccessOutcome> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(context, "projectId");
        if (!PlatformIdentity.IsPlatformProject(projectId))
        {
            return await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        }

        var owner = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, context, projectId, cancellationToken);
        return owner switch
        {
            OwnerSessionGranted granted => new AuthorizedProjectAccess(granted.Project),
            AccessDenied denied => denied,
        };
    }
}

internal static class FeatureGateHttp
{
    internal static string? QueryTenant(HttpRequest request) =>
        request.Query.Count == 0 ? null
            : request.Query.Count == 1 && request.Query.TryGetValue("tenantId", out var values) && values.Count == 1
                ? values.ToString()
                : string.Empty;

    internal static IResult Invalid(string message) => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", message);

    internal static async ValueTask<IResult> ChangeAsync(
        HttpContext context,
        FeatureGateAccess access,
        FeatureGateStore store,
        AuditStore audit,
        SetFeatureRequest? request,
        CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeAsync(context, cancellationToken);
        return outcome switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            AuthorizedProjectAccess when request is not null && context.Request.Query.Count != 0 => Invalid("Provide enabled and optional tenantId in the JSON body only."),
            AuthorizedProjectAccess when request is null && context.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: true } =>
                Invalid("Provide optional tenantId in the query only."),
            AuthorizedProjectAccess granted => await ApplyAsync(context, granted.Project.Id, store, audit, request, cancellationToken),
        };
    }

    private static async ValueTask<IResult> ApplyAsync(
        HttpContext context,
        string projectId,
        FeatureGateStore store,
        AuditStore audit,
        SetFeatureRequest? request,
        CancellationToken cancellationToken)
    {
        var key = AuthHttp.RouteValue(context, "key");
        var tenantId = request is null ? QueryTenant(context.Request) : request.TenantId;
        var result = request is null
            ? await store.DeleteAsync(projectId, key, tenantId, cancellationToken)
            : await store.SetAsync(projectId, key, tenantId, request.Enabled, cancellationToken);
        return result switch
        {
            FeatureChange { Changed: false } => Results.NoContent(),
            FeatureChange => await audit.RecordedAsync(
                context,
                Results.NoContent(),
                projectId,
                request is null ? AuditActions.FeatureDeleted : AuditActions.FeatureSet,
                AuditTargets.Feature,
                key,
                AuditStore.Details(("tenant_id", tenantId), ("enabled", request?.Enabled.ToString()))),
            SystemValidation invalid => Invalid(invalid.Message),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
    }
}
