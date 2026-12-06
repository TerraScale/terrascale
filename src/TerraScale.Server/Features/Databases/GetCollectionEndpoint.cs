using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class GetCollectionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}");
        Alias("/databases/{database}/collections/{collection}");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Get collection");
        Description("Returns a collection's mode, fields, relations and indexes. Requires the read scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await GetAsync(db.EngineKey, collection, cancellationToken),
        };
    }

    private async ValueTask<IResult> GetAsync(string dbKey, string collection, CancellationToken cancellationToken)
    {
        var res = await engine.GetCollectionAsync(dbKey, collection, cancellationToken);
        return res switch
        {
            CollectionDefinition def => Results.Json(def, ServerJson.Options),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
