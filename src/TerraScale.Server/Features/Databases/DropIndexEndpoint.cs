using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropIndexEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, AuditStore audit, CloudflarePurgeQueue purgeQueue) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}/indexes/{index}");
        Alias("/databases/{database}/collections/{collection}/indexes/{index}");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Drop index");
        Description("Removes a secondary index. Requires the admin scope for API keys.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var index = DatabaseAccess.RouteValue(HttpContext, "index");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DropAsync(db, collection, index, cancellationToken),
        };
    }

    private async ValueTask<IResult> DropAsync(AuthorizedDatabase db, string collection, string index, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        var res = await engine.DropIndexAsync(db.EngineKey, collection, index, cancellationToken);
        return res switch
        {
            IndexDeleted del => await CompleteDropAsync(db, collection, del),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            IndexNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "index_not_found", $"Index '{missing.Name}' not found on '{missing.Collection}'."),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private ValueTask<IResult> CompleteDropAsync(AuthorizedDatabase db, string collection, IndexDeleted del)
    {
        purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        return audit.RecordedAsync(
            HttpContext,
            Results.Json(new DeletedResponse(del.Name), ServerJson.Options),
            db.Project.Id,
            AuditActions.IndexDropped,
            AuditTargets.Index,
            del.Name,
            AuditStore.Details(("database", db.Database.Name), ("collection", collection)));
    }
}
