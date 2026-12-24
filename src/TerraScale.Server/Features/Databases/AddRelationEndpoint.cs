using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class AddRelationEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, DatabaseCatchUp catchUp, AuditStore audit, CloudflarePurgeQueue purgeQueue) : Endpoint<AddRelationRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/relations");
        Alias("/databases/{database}/collections/{collection}/relations");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Add relation");
        Description("Declares a named relation from this collection to another so queries can include related documents. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(AddRelationRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await AddAsync(db, collection, request.Relation, cancellationToken),
        };
    }

    private async ValueTask<IResult> AddAsync(AuthorizedDatabase db, string collection, RelationDefinition relation, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        if (await catchUp.FindReferencedAsync(db.EngineKey, relation, cancellationToken) is { } undecided)
        {
            return DatabaseCatchUp.Refusal(HttpContext, undecided);
        }

        var res = await engine.AddRelationAsync(db.EngineKey, collection, relation, cancellationToken);
        return res switch
        {
            CollectionDefinition def => await audit.RecordedAsync(
                HttpContext,
                Added(db, collection, def),
                db.Project.Id,
                AuditActions.RelationAdded,
                AuditTargets.Relation,
                relation.Name,
                AuditStore.Details(("database", db.Database.Name), ("collection", collection))),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Added(AuthorizedDatabase db, string collection, CollectionDefinition def)
    {
        purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        return Results.Json(def, ServerJson.Options);
    }
}
