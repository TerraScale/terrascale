using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Stacks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class DeleteProjectEndpoint(RequestAuth auth, SystemStore systemStore, StackBridge stacks) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Delete project");
        Description("Permanently deletes a project and everything in it. Requires the project owner's user session; API keys are rejected.");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await DeleteAsync(projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.DeleteProjectAsync(projectId, CheckComputeAsync, cancellationToken);
        return res switch
        {
            bool => Results.Json(new DeletedResponse(projectId), ServerJson.Options),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "platform_project_protected", c.Message),
            SystemBusy busy => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "database_busy", busy.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
            HostingError error => RequestAuth.ErrorResult(error.Status, error.Code, error.Message),
        };
    }

    private async ValueTask<HostingError?> CheckComputeAsync(string projectId, CancellationToken cancellationToken) =>
        await stacks.CheckProjectsAsync([projectId], cancellationToken) switch
        {
            bool => null,
            HostingError error => error,
        };
}
