using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class GetAuthPageEndpoint(SystemStore systemStore, AuthPageStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/auth/page");
        AllowAnonymous();
        Tags("Auth");
        Summary("Get the hosted sign-in page settings");
        Description("Returns the branding and sign-in methods that the project's hosted sign-in page shows. The response is public so a custom sign-in screen can render the same choices. Projects without saved settings return the defaults with customized set to false.");
        Produces<AuthPageSettings>();
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var project = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return project switch
        {
            ProjectInfo found => await store.GetAsync(found.Id, cancellationToken) switch
            {
                AuthPageSettings settings => Results.Json(settings, ServerJson.Options),
                SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            },
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
    }
}

public sealed class UpdateAuthPageEndpoint(FeatureGateAccess access, AuthPageStore store, AuditStore audit) : Endpoint<UpdateAuthPageRequest, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/auth/page");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Customize the hosted sign-in page");
        Description("Replaces the hosted sign-in page branding and enabled sign-in methods. Email and password sign-in must stay enabled. Requires an owner or admin session.");
        Produces<AuthPageSettings>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateAuthPageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AuthHttp.NoStore(HttpContext);
        var outcome = await access.AuthorizeAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            AuthorizedProjectAccess granted => await AuthPageHttp.ApplyAsync(
                HttpContext,
                granted.Project.Id,
                store,
                audit,
                AuditActions.AuthPageUpdated,
                await store.SetAsync(granted.Project.Id, request.Branding, request.Methods, cancellationToken),
                cancellationToken),
        };
    }
}

public sealed class ResetAuthPageEndpoint(FeatureGateAccess access, AuthPageStore store, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/auth/page");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Reset the hosted sign-in page");
        Description("Removes saved branding and sign-in methods so the hosted sign-in page uses the defaults again. Requires an owner or admin session.");
        Produces<AuthPageSettings>();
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
            AuthorizedProjectAccess granted => await AuthPageHttp.ApplyAsync(
                HttpContext,
                granted.Project.Id,
                store,
                audit,
                AuditActions.AuthPageReset,
                await store.ResetAsync(granted.Project.Id, cancellationToken),
                cancellationToken),
        };
    }
}

internal static class AuthPageHttp
{
    internal static async ValueTask<IResult> ApplyAsync(
        HttpContext context,
        string projectId,
        AuthPageStore store,
        AuditStore audit,
        string action,
        AuthPageChangeOutcome change,
        CancellationToken cancellationToken)
    {
        return change switch
        {
            AuthPageChange { Changed: false } => await CurrentAsync(projectId, store, cancellationToken),
            AuthPageChange => await audit.RecordedAsync(
                context,
                await CurrentAsync(projectId, store, cancellationToken),
                projectId,
                action,
                AuditTargets.AuthPage,
                projectId,
                AuditStore.Details()),
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
    }

    private static async ValueTask<IResult> CurrentAsync(string projectId, AuthPageStore store, CancellationToken cancellationToken) =>
        await store.GetAsync(projectId, cancellationToken) switch
        {
            AuthPageSettings settings => Results.Json(settings, ServerJson.Options),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
}
