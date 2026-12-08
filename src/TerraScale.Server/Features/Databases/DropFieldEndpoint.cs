using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropFieldEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, AuditStore audit, CloudflarePurgeQueue purgeQueue) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}/fields/{field}");
        Alias("/databases/{database}/collections/{collection}/fields/{field}");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Drop field");
        Description("Removes a field from a schema collection. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var field = DatabaseAccess.RouteValue(HttpContext, "field");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DropAsync(db, collection, field, cancellationToken),
        };
    }

    private async ValueTask<IResult> DropAsync(AuthorizedDatabase db, string collection, string field, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        var res = await engine.DropFieldAsync(db.EngineKey, collection, field, cancellationToken);
        if (res is CollectionDefinition)
        {
            purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
            await audit.RecordAsync(
                HttpContext,
                db.Project.Id,
                AuditActions.FieldDropped,
                AuditTargets.Field,
                field,
                AuditStore.Details(("database", db.Database.Name), ("collection", collection)));
        }

        return SchemaChangeResults.Map(res);
    }
}
