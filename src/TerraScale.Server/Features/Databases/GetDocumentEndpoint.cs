using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class GetDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, ServerConfig config) : Endpoint<GetDocumentRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Get document");
        Description("Returns one document by id. Use include to embed related documents and select to return only some fields. Requires the read scope.");
        Produces<StoredDocument>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(GetDocumentRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        var access = await dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseRead(request) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                DocumentReadOptions options => await GetAsync(db, collection, id, options, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> GetAsync(
        AuthorizedDocumentRead db,
        string collection,
        string id,
        DocumentReadOptions options,
        CancellationToken cancellationToken)
    {
        var res = await engine.GetDocumentAsync(db.EngineKey, collection, id, options.Include, options.Select, cancellationToken);
        return res switch
        {
            StoredDocument doc => FormatSuccess(db, collection, doc),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult FormatSuccess(AuthorizedDocumentRead db, string collection, StoredDocument doc)
    {
        if (!db.EdgeCacheable)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.Document(doc);
        }

        string[] tags =
        [
            ReadCacheHeaders.DatabaseTag(db.Project.Id, db.Database.Name),
            ReadCacheHeaders.CollectionTag(db.Project.Id, db.Database.Name, collection),
            ReadCacheHeaders.DocumentTag(db.Project.Id, db.Database.Name, collection, doc.Id),
        ];
        return DirectJson.CacheableDocument(doc, config, tags);
    }
}
