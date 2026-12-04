using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListDatabasesEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases");
        AuthenticateInHandler();
        Tags("Databases");
        Produces<DatabaseListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await ListAsync(projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListDatabasesAsync(projectId, cancellationToken);
        return res switch
        {
            IReadOnlyList<DatabaseInfo> items => Results.Json(new DatabaseListResponse(items), ServerJsonContext.Default.DatabaseListResponse),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
