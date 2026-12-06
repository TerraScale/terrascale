using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class GetProjectEndpoint(RequestAuth auth) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Get project");
        Description("Returns a project's details. Accepts the owner's session or an API key for that project.");
        Produces<ProjectInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => Results.Json(granted.Project, ServerJson.Options),
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
        };
    }
}
