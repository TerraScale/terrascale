using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CountDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, ServerConfig config) : Endpoint<CountDocumentsRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/count");
        Alias("/databases/{database}/collections/{collection}/count");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Count documents");
        Description("Counts the documents in a collection, optionally narrowed by a where filter (shorthand such as {\"status\":\"open\"} or canonical JSON). Requires the read scope; honors X-TerraScale-Bookmark for read-your-writes.");
        Produces<CountDocumentsResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CountDocumentsRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseCount(request) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                QueryRequest query => await CountAsync(db, collection, query, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> CountAsync(AuthorizedDocumentRead db, string collection, QueryRequest query, CancellationToken cancellationToken)
    {
        var res = await engine.CountDocumentsAsync(db.EngineKey, collection, query.Where, cancellationToken);
        return res switch
        {
            long count => FormatSuccess(db, collection, count),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult FormatSuccess(AuthorizedDocumentRead db, string collection, long count)
    {
        if (!db.EdgeCacheable)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.Count(count);
        }

        string[] tags =
        [
            ReadCacheHeaders.DatabaseTag(db.Project.Id, db.Database.Name),
            ReadCacheHeaders.CollectionTag(db.Project.Id, db.Database.Name, collection),
        ];
        return DirectJson.CacheableCount(count, config, tags);
    }
}
