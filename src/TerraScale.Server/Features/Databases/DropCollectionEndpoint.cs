using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropCollectionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}");
        Alias("/databases/{database}/collections/{collection}");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Drop collection");
        Description("Permanently deletes a collection and its documents. Requires the admin scope for API keys.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DropAsync(db.EngineKey, collection, cancellationToken),
        };
    }

    private async ValueTask<IResult> DropAsync(string dbKey, string collection, CancellationToken cancellationToken)
    {
        var res = await engine.DropCollectionAsync(dbKey, collection, cancellationToken);
        return res switch
        {
            CollectionDeleted del => Results.Json(new DeletedResponse(del.Name), ServerJson.Options),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
