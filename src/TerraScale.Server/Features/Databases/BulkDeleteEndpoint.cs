using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class BulkDeleteEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<BulkDeleteRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/bulk/delete");
        Alias("/databases/{database}/collections/{collection}/bulk/delete");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Bulk delete documents");
        Description("Deletes every document that matches a where filter and returns matched and affected counts. Requires the write scope for API keys.");
        Produces<BulkWriteResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(BulkDeleteRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => PlatformGuards.CheckBulkWrite(db, collection, isDelete: true) is { } blocked
                ? blocked
                : BulkResults.Map(await engine.DeleteManyAsync(db.EngineKey, collection, request, cancellationToken)),
        };
    }
}
