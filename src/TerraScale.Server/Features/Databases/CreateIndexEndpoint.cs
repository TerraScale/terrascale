using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateIndexEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, AuditStore audit, CloudflarePurgeQueue purgeQueue) : Endpoint<CreateIndexRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/indexes");
        Alias("/databases/{database}/collections/{collection}/indexes");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Create index");
        Description("Creates a secondary index on one or more fields to speed up filters and sorts. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CreateIndexRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await CreateAsync(db, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(AuthorizedDatabase db, string collection, CreateIndexRequest request, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        var res = await engine.CreateIndexAsync(db.EngineKey, collection, request, cancellationToken);
        return res switch
        {
            CollectionDefinition def => await audit.RecordedAsync(
                HttpContext,
                Created(db, collection, def),
                db.Project.Id,
                AuditActions.IndexCreated,
                AuditTargets.Index,
                request.Name,
                AuditStore.Details(("database", db.Database.Name), ("collection", collection))),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Created(AuthorizedDatabase db, string collection, CollectionDefinition def)
    {
        purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        return Results.Json(def, ServerJson.Options, statusCode: StatusCodes.Status201Created);
    }
}
