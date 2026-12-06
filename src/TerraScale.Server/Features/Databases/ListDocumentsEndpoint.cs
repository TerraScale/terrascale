using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/documents");
        Alias("/databases/{database}/collections/{collection}/documents");
        AuthenticateInHandler();
        Tags("Documents");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => DocumentQueryStringParser.ParseQuery(HttpContext.Request.Query) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                QueryRequest request => await QueryAsync(db.EngineKey, collection, request, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> QueryAsync(string dbKey, string collection, QueryRequest request, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(dbKey, collection, request, cancellationToken);
        return res switch
        {
            QueryResponse resp => Results.Json(resp, ServerJson.Options),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
