using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropCollectionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, AuditStore audit, CloudflarePurgeQueue purgeQueue) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}");
        Alias("/databases/{database}/collections/{collection}");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Drop collection");
        Description("Permanently deletes a collection and its documents. Requires the admin scope for API keys.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DropAsync(db, collection, cancellationToken),
        };
    }

    private async ValueTask<IResult> DropAsync(AuthorizedDatabase db, string collection, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        var res = await engine.DropCollectionAsync(db.EngineKey, collection, cancellationToken);
        return res switch
        {
            CollectionDeleted del => await CompleteDropAsync(db, del),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private ValueTask<IResult> CompleteDropAsync(AuthorizedDatabase db, CollectionDeleted del)
    {
        purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, del.Name);
        return audit.RecordedAsync(
            HttpContext,
            Results.Json(new DeletedResponse(del.Name), ServerJson.Options),
            db.Project.Id,
            AuditActions.CollectionDeleted,
            AuditTargets.Collection,
            del.Name,
            AuditStore.Details(("database", db.Database.Name)));
    }
}
