using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DeleteDatabaseEndpoint(
    DatabaseAccess dbAccess,
    SystemStore systemStore,
    AuditStore audit,
    TenantDatabaseActivation activation,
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
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase granted => await DeleteAsync(granted.Database, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        var res = await systemStore.DeleteDatabaseCheckedAsync(database.ProjectId, database.Name, cancellationToken);
        return res switch
        {
            bool => await CompleteDeleteAsync(database),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", nf.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "system_database_protected", c.Message),
            SystemBusy busy => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "database_busy", busy.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteDeleteAsync(DatabaseInfo database)
    {
        purgeQueue.EnqueueDatabase(database.ProjectId, database.Name);
        await activation.ForgetAsync(database, CancellationToken.None);
        await audit.RecordAsync(HttpContext, database.ProjectId, AuditActions.DatabaseDeleted, AuditTargets.Database, database.Name);
        return Results.Json(new DeletedResponse(database.Name), ServerJson.Options);
    }
}
