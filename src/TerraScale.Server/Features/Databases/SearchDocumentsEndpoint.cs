using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<SearchRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/search");
        Alias("/databases/{database}/collections/{collection}/search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents (body)");
        Description("Full-text search with a JSON body: query, optional where filter, include, select and limit/offset. Results are ranked by relevance. Requires the read scope for API keys.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await SearchAsync(db.EngineKey, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> SearchAsync(string dbKey, string collection, SearchRequest request, CancellationToken cancellationToken)
    {
        if (request is not { Include.Count: > 0 })
        {
            var buffer = DirectJson.RentRawBuffer();
            var handedOff = false;
            try
            {
                var rawRes = await engine.SearchJsonAsync(dbKey, collection, request, buffer, cancellationToken);
                switch (rawRes)
                {
                    case RawJsonWritten:
                        handedOff = true;
                        return DirectJson.RawBytes(buffer);
                    case CollectionNotFound nf:
                        return RequestAuth.MapEngineError(nf);
                    case EngineValidationFailure v:
                        return RequestAuth.MapEngineError(v);
                    case StorageFailure s:
                        return RequestAuth.MapEngineError(s);
                }
            }
            finally
            {
                if (!handedOff)
                {
                    DirectJson.ReturnRawBuffer(buffer);
                }
            }
        }

        var res = await engine.SearchAsync(dbKey, collection, request, cancellationToken);
        return res switch
        {
            QueryResponse resp => DirectJson.Query(resp),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
