using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DeleteDatabaseEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    PlatformEventBus eventBus,
    TimeProvider timeProvider,
    AuditStore audit,
    CloudflarePurgeQueue purgeQueue) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}");
        Alias("/databases/{database}");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("Delete database");
        Description("Permanently deletes a database and all of its collections. Requires the admin scope for API keys.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var database = DatabaseAccess.RouteValue(HttpContext, "database");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await DeleteAsync(granted.Project.Id, database, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, string database, CancellationToken cancellationToken)
    {
        RequestAuth.MarkAuthorizedDatabase(HttpContext, database);
        var res = await systemStore.DeleteDatabaseCheckedAsync(projectId, database, cancellationToken);
        return res switch
        {
            bool => await CompleteDeleteAsync(projectId, database),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", nf.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "system_database_protected", c.Message),
            SystemBusy busy => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "database_busy", busy.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteDeleteAsync(string projectId, string database)
    {
        purgeQueue.EnqueueDatabase(projectId, database);
        eventBus.Publish(new DatabaseDeletedEvent(projectId, database, timeProvider.GetUtcNow()));
        await audit.RecordAsync(HttpContext, projectId, AuditActions.DatabaseDeleted, AuditTargets.Database, database);
        return Results.Json(new DeletedResponse(database), ServerJson.Options);
    }
}
