using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DeleteDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Delete document");
        Description("Deletes a document by id, applying cascade and restrict rules on references. Supports If-Match / expectedUpdatedAt preconditions. Requires the write scope for API keys.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DeleteAsync(db, collection, id, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(AuthorizedDatabase db, string collection, string id, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckDocumentDelete(db, collection, id) is { } blocked)
        {
            return blocked;
        }

        var dbKey = db.EngineKey;
        if (Preconditions.ReadExpectedVersion(HttpContext) is { } expected)
        {
            var conditional = await engine.DeleteDocumentConditionalAsync(dbKey, collection, id, expected, cancellationToken);
            return conditional switch
            {
                DocumentDeleted del => Deleted(db, collection, del.Id),
                CollectionNotFound nf => RequestAuth.MapEngineError(nf),
                DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
                PreconditionFailed pf => Preconditions.Failed(pf),
                EngineValidationFailure v => RequestAuth.MapEngineError(v),
                ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
                StorageFailure s => RequestAuth.MapEngineError(s),
            };
        }

        var res = await engine.DeleteDocumentAsync(dbKey, collection, id, cancellationToken);
        return res switch
        {
            DocumentDeleted del => Deleted(db, collection, del.Id),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Deleted(AuthorizedDatabase db, string collection, string id)
    {
        purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, collection, id);
        return DirectJson.Deleted(id);
    }
}
