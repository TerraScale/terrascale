using System.Diagnostics;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class ListProjectsEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects");
        AuthenticateInHandler();
        Tags("Projects");
        Produces<ProjectListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await ListForOwnerAsync(user.UserId, cancellationToken),
            AuthenticatedApiKey key => await SingleProjectForKeyAsync(key.ProjectId, cancellationToken),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
            null => throw new UnreachableException(),
        };
    }

    private async ValueTask<IResult> ListForOwnerAsync(string ownerId, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListProjectsAsync(ownerId, cancellationToken);
        return res switch
        {
            IReadOnlyList<ProjectInfo> items => Results.Json(new ProjectListResponse(items), ServerJsonContext.Default.ProjectListResponse),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> SingleProjectForKeyAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return res switch
        {
            ProjectInfo p => Results.Json(new ProjectListResponse([p]), ServerJsonContext.Default.ProjectListResponse),
            SystemNotFound => Results.Json(new ProjectListResponse([]), ServerJsonContext.Default.ProjectListResponse),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
