using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DeleteDatabaseEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    PlatformEventBus eventBus,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}");
        AuthenticateInHandler();
        Tags("Databases");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var database = DatabaseAccess.RouteValue(HttpContext, "database");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await DeleteAsync(projectId, database, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, string database, CancellationToken cancellationToken)
    {
        var res = await systemStore.DeleteDatabaseAsync(projectId, database, cancellationToken);
        return res switch
        {
            bool => CompleteDelete(projectId, database),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult CompleteDelete(string projectId, string database)
    {
        eventBus.Publish(new DatabaseDeletedEvent(projectId, database, timeProvider.GetUtcNow()));
        return Results.Json(new DeletedResponse(database), ServerJson.Options);
    }
}
