using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Transfers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class UpdateProjectEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit, ProjectRouter router) : Endpoint<UpdateProjectRequest, IResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Update project");
        Description("Renames a project. Requires the project owner's user session; API keys are rejected.");
        Produces<ProjectInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateProjectRequest request, CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await RenameAsync(granted.User, projectId, request.Name, cancellationToken),
        };
    }

    private async ValueTask<IResult> RenameAsync(AuthenticatedUser user, string projectId, string? name, CancellationToken cancellationToken)
    {
        if (name is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required.");
        }

        var reply = await router.RunAsync(
            new ProjectAuthorityCommand(
                ProjectAuthorityKinds.RenameProject,
                string.Empty,
                user.UserId,
                user.Email,
                projectId,
                Payload: JsonSerializer.SerializeToElement(new ProjectRenamePayload(name), ServerJson.Options)),
            cancellationToken);
        if (reply.Status == StatusCodes.Status200OK && ProjectRouter.Read<ProjectInfo>(reply) is { } project)
        {
            await audit.RecordAsync(HttpContext, project.Id, AuditActions.ProjectUpdated, AuditTargets.Project, project.Id, AuditStore.Details(("name", project.Name)));
        }

        return ProjectRouter.ToResult(HttpContext, reply);
    }
}
