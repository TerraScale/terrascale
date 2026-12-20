using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class UpsertDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue, ReplicationCoordinator coordinator) : Endpoint<JsonElement, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Upsert document");
        Description("Creates or fully replaces a document by id. Supplying one version via If-Match or expectedUpdatedAt restricts the write to an existing document whose updatedAt matches. Requires the write scope for API keys.");
        Produces<StoredDocument>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(JsonElement request, CancellationToken cancellationToken)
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
                DocumentPrecondition condition => await UpsertAsync(db, collection, id, request, condition, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> UpsertAsync(AuthorizedDatabase db, string collection, string id, JsonElement payload, DocumentPrecondition condition, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckDocumentUpdate(db, collection, id, payload, partial: false) is { } blocked)
        {
            return blocked;
        }

        var dbKey = db.EngineKey;
        var commit = coordinator.BeginCommitScope();
        if (condition.ExpectedUpdatedAt is { } expected)
        {
            var conditional = await engine.UpdateDocumentConditionalAsync(dbKey, collection, id, payload, partial: false, expected, cancellationToken);
            return conditional switch
            {
                StoredDocument doc => Upserted(db, collection, doc, commit),
                CollectionNotFound nf => RequestAuth.MapEngineError(nf),
                DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
                PreconditionFailed pf => Preconditions.Failed(pf),
                EngineValidationFailure v => RequestAuth.MapEngineError(v),
                UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
                ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
                StorageFailure s => RequestAuth.MapEngineError(s),
            };
        }

        var res = await engine.UpsertDocumentAsync(dbKey, collection, id, payload, cancellationToken);
        return res switch
        {
            StoredDocument doc => Upserted(db, collection, doc, commit),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Upserted(AuthorizedDatabase db, string collection, StoredDocument doc, CommitBookmarkSlot commit)
    {
        if (ReplicationCoordinator.IsReplicableDatabaseKey(db.EngineKey)
            && commit.Resolve(db.EngineKey)?.Format() is { } bookmark)
        {
            HttpContext.Response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = bookmark;
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsWritten: 1);
        purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, collection, doc.Id);
        return DirectJson.Document(doc);
    }
}
