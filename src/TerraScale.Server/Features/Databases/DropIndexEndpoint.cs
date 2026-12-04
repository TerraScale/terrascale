using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropIndexEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}/indexes/{index}");
        AuthenticateInHandler();
        Tags("Collections");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var index = DatabaseAccess.RouteValue(HttpContext, "index");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DropAsync(db.EngineKey, collection, index, cancellationToken),
        };
    }

    private async ValueTask<IResult> DropAsync(string dbKey, string collection, string index, CancellationToken cancellationToken)
    {
        var res = await engine.DropIndexAsync(dbKey, collection, index, cancellationToken);
        return res switch
        {
            IndexDeleted del => Results.Json(new DeletedResponse(del.Name), ServerJsonContext.Default.DeletedResponse),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
