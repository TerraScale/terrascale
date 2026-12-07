using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<JsonElement, IResult>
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
                : await InsertAsync(db.EngineKey, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> InsertAsync(string dbKey, string collection, JsonElement payload, CancellationToken cancellationToken)
    {
        var res = await engine.InsertDocumentAsync(dbKey, collection, payload, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc => Results.Json(doc, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
