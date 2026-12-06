using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListDatabasesEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases");
        Alias("/databases");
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
            AuthorizedProjectAccess granted => await ListAsync(granted.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var parsed = CursorPagination.Parse(HttpContext.Request);
        return parsed switch
        {
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            PageRequest page => await ReadPageAsync(projectId, page, cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadPageAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListDatabasesAsync(projectId, page, cancellationToken);
        return res switch
        {
            ItemPage<DatabaseInfo> items => Results.Json(new DatabaseListResponse(items.Items, items.NextCursor), ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
