using System.Diagnostics;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class CreateProjectEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<CreateProjectRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects");
        AuthenticateInHandler();
        Tags("Projects");
        Produces<ProjectInfo>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CreateProjectRequest request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await CreateForOwnerAsync(user.UserId, request.Name, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required to create projects."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
            null => throw new UnreachableException(),
        };
    }

    private async ValueTask<IResult> CreateForOwnerAsync(string ownerId, string name, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateProjectAsync(ownerId, name, cancellationToken);
        return res switch
        {
            ProjectInfo p => Results.Json(p, ServerJsonContext.Default.ProjectInfo, statusCode: StatusCodes.Status201Created),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
