using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class DeleteProjectEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}");
        AuthenticateInHandler();
        Tags("Projects");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted => await DeleteAsync(projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.DeleteProjectAsync(projectId, cancellationToken);
        return res switch
        {
            bool => Results.Json(new DeletedResponse(projectId), ServerJson.Options),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemBusy busy => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "database_busy", busy.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
