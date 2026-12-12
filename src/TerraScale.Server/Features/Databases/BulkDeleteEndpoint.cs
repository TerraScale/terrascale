using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class BulkDeleteEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue) : Endpoint<BulkDeleteRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/bulk/delete");
        Alias("/databases/{database}/collections/{collection}/bulk/delete");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Bulk delete documents");
        Description($"Atomically deletes every document matching the required where filter. The request fails if more than {DocumentEngine.MaxBulkDocuments} documents match. Returns matched and affected counts and the affected document ids. Requires the write scope for API keys.");
        Produces<BulkWriteResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(BulkDeleteRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DeleteAsync(db, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(AuthorizedDatabase db, string collection, BulkDeleteRequest request, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckBulkWrite(db, collection, isDelete: true) is { } blocked)
        {
            return blocked;
        }

        var outcome = await engine.DeleteManyAsync(db.EngineKey, collection, request, cancellationToken);
        if (outcome is BulkWriteResponse { Affected: > 0 } bulk)
        {
            HttpContext.Features.Set(new Analytics.DocumentWork(RowsWritten: bulk.Affected));
            purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        }

        return BulkResults.Map(outcome);
    }
}
