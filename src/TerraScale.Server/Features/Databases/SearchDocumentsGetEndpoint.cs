using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsGetEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, ServerConfig config) : Endpoint<SearchDocumentsGetRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/search");
        Alias("/databases/{database}/collections/{collection}/search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents");
        Description("Full-text search over a collection's searchable fields with q, ranked by relevance. Combine with a where filter, include and select; page with limit/offset (cursor and sort are rejected). Requires the read scope.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(SearchDocumentsGetRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseSearch(request, HttpContext.Request.Query) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                SearchRequest search => await SearchAsync(db, collection, search, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> SearchAsync(AuthorizedDocumentRead db, string collection, SearchRequest request, CancellationToken cancellationToken)
    {
        var res = await engine.SearchAsync(db.EngineKey, collection, request, cancellationToken);
        return res switch
        {
            QueryResponse resp => FormatSuccess(db, collection, resp),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult FormatSuccess(AuthorizedDocumentRead db, string collection, QueryResponse resp)
    {
        if (!db.EdgeCacheable)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.Query(resp);
        }

        string[] tags =
        [
            ReadCacheHeaders.DatabaseTag(db.Project.Id, db.Database.Name),
            ReadCacheHeaders.CollectionTag(db.Project.Id, db.Database.Name, collection),
        ];
        return DirectJson.CacheableQuery(resp, config, tags);
    }
}
