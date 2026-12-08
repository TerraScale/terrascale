using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class UpsertDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue) : Endpoint<JsonElement, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Upsert document");
        Description("Creates or fully replaces a document by id. With If-Match / expectedUpdatedAt it only replaces an existing document whose updatedAt matches. Requires the write scope for API keys.");
        Produces<StoredDocument>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await UpsertAsync(db, collection, id, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> UpsertAsync(AuthorizedDatabase db, string collection, string id, JsonElement payload, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckDocumentUpdate(db, collection, id, payload, partial: false) is { } blocked)
        {
            return blocked;
        }

        var dbKey = db.EngineKey;
        if (Preconditions.ReadExpectedVersion(HttpContext) is { } expected)
        {
            var conditional = await engine.UpdateDocumentConditionalAsync(dbKey, collection, id, payload, partial: false, expected, cancellationToken);
            return conditional switch
            {
                StoredDocument doc => Upserted(db, collection, doc),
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
            StoredDocument doc => Upserted(db, collection, doc),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Upserted(AuthorizedDatabase db, string collection, StoredDocument doc)
    {
        purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, collection, doc.Id);
        return DirectJson.Document(doc);
    }
}
