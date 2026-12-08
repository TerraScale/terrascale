using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class BulkUpdateEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue) : Endpoint<BulkUpdateRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/bulk/update");
        Alias("/databases/{database}/collections/{collection}/bulk/update");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Bulk update documents");
        Description("Applies a partial set update to every document that matches a where filter. Requires the write scope for API keys.");
        Produces<BulkWriteResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(BulkUpdateRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await UpdateAsync(db, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> UpdateAsync(AuthorizedDatabase db, string collection, BulkUpdateRequest request, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckBulkWrite(db, collection, isDelete: false) is { } blocked)
        {
            return blocked;
        }

        var outcome = await engine.UpdateManyAsync(db.EngineKey, collection, request, cancellationToken);
        if (outcome is BulkWriteResponse)
        {
            purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        }

        return BulkResults.Map(outcome);
    }
}
