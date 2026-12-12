using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue) : Endpoint<JsonElement, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/documents");
        Alias("/databases/{database}/collections/{collection}/documents");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Create document");
        Description("Inserts one document; the body is the document and may include an id. Requires the write scope for API keys.");
        Produces<StoredDocument>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => PlatformGuards.CheckLedgerWrite(db, collection) is { } blocked
                ? blocked
                : await InsertAsync(db, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> InsertAsync(AuthorizedDatabase db, string collection, JsonElement payload, CancellationToken cancellationToken)
    {
        var res = await engine.InsertDocumentAsync(db.EngineKey, collection, payload, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc => Created(db, collection, doc),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Created(AuthorizedDatabase db, string collection, StoredDocument doc)
    {
        HttpContext.Features.Set(new Analytics.DocumentWork(RowsWritten: 1));
        purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, collection, doc.Id);
        return DirectJson.Document(doc, StatusCodes.Status201Created);
    }
}
