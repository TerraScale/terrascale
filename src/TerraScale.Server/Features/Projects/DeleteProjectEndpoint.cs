using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Transfers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class DeleteProjectEndpoint(RequestAuth auth, SystemStore systemStore, ProjectRouter router) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Delete project");
        Description("Permanently deletes a project and everything in it. The project and its API keys stop working at once; its data is removed in the background. Requires the project owner's user session; API keys are rejected.");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await DeleteAsync(granted.User, projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(AuthenticatedUser user, string projectId, CancellationToken cancellationToken)
    {
        var reply = await router.RunAsync(
            new ProjectAuthorityCommand(ProjectAuthorityKinds.DeleteProject, string.Empty, user.UserId, user.Email, projectId),
            cancellationToken);
        return ProjectRouter.ToResult(HttpContext, reply);
    }
}
