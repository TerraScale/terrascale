using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DeleteDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue, ReplicationCoordinator coordinator) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Delete document");
        Description("Deletes a document by id, applying cascade and restrict rules on references. Optionally supply one version via If-Match or expectedUpdatedAt. Requires the write scope for API keys.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => Preconditions.ReadExpectedVersion(HttpContext) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                DocumentPrecondition condition => await DeleteAsync(db, collection, id, condition, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> DeleteAsync(AuthorizedDatabase db, string collection, string id, DocumentPrecondition condition, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckDocumentDelete(db, collection, id) is { } blocked)
        {
            return blocked;
        }

        var dbKey = db.EngineKey;
        var commit = coordinator.BeginCommitScope();
        if (condition.ExpectedUpdatedAt is { } expected)
        {
            var conditional = await engine.DeleteDocumentConditionalAsync(dbKey, collection, id, expected, cancellationToken);
            return conditional switch
            {
                DocumentDeleted del => Deleted(db, collection, del.Id, commit),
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
            DocumentDeleted del => Deleted(db, collection, del.Id, commit),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Deleted(AuthorizedDatabase db, string collection, string id, CommitBookmarkSlot commit)
    {
        if (ReplicationCoordinator.IsReplicableDatabaseKey(db.EngineKey)
            && commit.Resolve(db.EngineKey)?.Format() is { } bookmark)
        {
            HttpContext.Response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = bookmark;
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsWritten: 1);
        purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, collection, id);
        return DirectJson.Deleted(id);
    }
}
