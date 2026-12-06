using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsGetEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<SearchDocumentsGetRequest, IResult>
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
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => DocumentQueryStringParser.ParseSearch(request, HttpContext.Request.Query) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                SearchRequest search => await SearchAsync(db.EngineKey, collection, search, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> SearchAsync(string dbKey, string collection, SearchRequest request, CancellationToken cancellationToken)
    {
        var res = await engine.SearchAsync(dbKey, collection, request, cancellationToken);
        return res switch
        {
            QueryResponse resp => Results.Json(resp, ServerJson.Options),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
