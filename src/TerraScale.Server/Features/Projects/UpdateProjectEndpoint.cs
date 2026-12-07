using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class UpdateProjectEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit) : Endpoint<UpdateProjectRequest, IResult>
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
            OwnerSessionGranted => await RenameAsync(projectId, request.Name, cancellationToken),
        };
    }

    private async ValueTask<IResult> RenameAsync(string projectId, string? name, CancellationToken cancellationToken)
    {
        if (name is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required.");
        }

        var res = await systemStore.RenameProjectAsync(projectId, name, cancellationToken);
        return res switch
        {
            ProjectInfo project => await audit.RecordedAsync(
                HttpContext,
                Results.Json(project, ServerJson.Options),
                project.Id,
                AuditActions.ProjectUpdated,
                AuditTargets.Project,
                project.Id,
                AuditStore.Details(("name", project.Name))),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemConflict c when PlatformIdentity.IsPlatformProject(projectId) =>
                RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "platform_project_protected", c.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
