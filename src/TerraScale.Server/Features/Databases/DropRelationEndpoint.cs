using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropRelationEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, AuditStore audit, CloudflarePurgeQueue purgeQueue) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/collections/{collection}/relations/{relation}");
        Alias("/databases/{database}/collections/{collection}/relations/{relation}");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Drop relation");
        Description("Removes a named relation from a collection. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var relation = DatabaseAccess.RouteValue(HttpContext, "relation");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await DropAsync(db, collection, relation, cancellationToken),
        };
    }

    private async ValueTask<IResult> DropAsync(AuthorizedDatabase db, string collection, string relation, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        var res = await engine.DropRelationAsync(db.EngineKey, collection, relation, cancellationToken);
        if (res is CollectionDefinition)
        {
            purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
            await audit.RecordAsync(
                HttpContext,
                db.Project.Id,
                AuditActions.RelationDropped,
                AuditTargets.Relation,
                relation,
                AuditStore.Details(("database", db.Database.Name), ("collection", collection)));
        }

        return SchemaChangeResults.Map(res);
    }
}
