using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class QueryDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<QueryRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/query");
        Alias("/databases/{database}/collections/{collection}/query");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Query documents");
        Description("Queries documents with a JSON body: where filter (shorthand or canonical), sort, include, select and limit/offset or cursor paging. Requires the read scope for API keys.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await QueryAsync(db.EngineKey, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> QueryAsync(string dbKey, string collection, QueryRequest request, CancellationToken cancellationToken)
    {
        if (request is not { Include.Count: > 0 })
        {
            var buffer = DirectJson.RentRawBuffer();
            var handedOff = false;
            try
            {
                var rawRes = await engine.QueryJsonAsync(dbKey, collection, request, buffer, cancellationToken);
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

        var res = await engine.QueryAsync(dbKey, collection, request, cancellationToken);
        return res switch
        {
            QueryResponse resp => DirectJson.Query(resp),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
