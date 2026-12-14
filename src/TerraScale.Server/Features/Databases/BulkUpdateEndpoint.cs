using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Billing;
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
        Description($"Atomically applies a partial update to every document matching the required where filter. The request fails if more than {DocumentEngine.MaxBulkDocuments} documents match. Returns matched and affected counts and the affected document ids. Each affected document counts as one database operation. No operations are charged if the batch rolls back or matches no documents. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<BulkWriteResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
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
        if (PlatformGuards.CheckBulkWrite(db, collection, isDelete: false, set: request.Set) is { } blocked)
        {
            return blocked;
        }

        using var batch = new BatchReservation(HttpContext);
        var outcome = await engine.UpdateManyAsync(db.EngineKey, collection, request, batch.TryReserve, cancellationToken);
        if (outcome is BulkWriteResponse { Affected: > 0 } bulk)
        {
            batch.Commit(bulk.Affected);
            purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        }

        return BulkResults.Map(outcome);
    }
}
