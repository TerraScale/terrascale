using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class AddFieldEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, DatabaseCatchUp catchUp, AuditStore audit, CloudflarePurgeQueue purgeQueue) : Endpoint<AddFieldRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/fields");
        Alias("/databases/{database}/collections/{collection}/fields");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Add field");
        Description("Adds a field to a schema collection. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(AddFieldRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await AddAsync(db, collection, request.Field, cancellationToken),
        };
    }

    private async ValueTask<IResult> AddAsync(AuthorizedDatabase db, string collection, FieldDefinition field, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        if (await catchUp.FindReferencedAsync(db.EngineKey, field, cancellationToken) is { } undecided)
        {
            return DatabaseCatchUp.Refusal(HttpContext, undecided);
        }

        var res = await engine.AddFieldAsync(db.EngineKey, collection, field, cancellationToken);
        return res switch
        {
            CollectionDefinition def => await audit.RecordedAsync(
                HttpContext,
                Added(db, collection, def),
                db.Project.Id,
                AuditActions.FieldAdded,
                AuditTargets.Field,
                field.Name,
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
