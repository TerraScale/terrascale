using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateDatabaseEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<CreateDatabaseRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases");
        AuthenticateInHandler();
        Tags("Databases");
        Produces<DatabaseInfo>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateDatabaseRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await CreateAsync(projectId, request.Name, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateDatabaseAsync(projectId, name, cancellationToken);
        return res switch
        {
            DatabaseInfo db => Results.Json(db, ServerJsonContext.Default.DatabaseInfo, statusCode: StatusCodes.Status201Created),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
