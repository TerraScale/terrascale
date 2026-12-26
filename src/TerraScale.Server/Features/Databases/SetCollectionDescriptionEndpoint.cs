using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SetCollectionDescriptionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, AuditStore audit, CloudflarePurgeQueue purgeQueue) : Endpoint<SetCollectionDescriptionRequest, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/databases/{database}/collections/{collection}/description");
        Alias("/databases/{database}/collections/{collection}/description");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Set collection description");
        Description("Sets a plain text description of up to 500 characters. Send an empty string to clear it. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(SetCollectionDescriptionRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await SetAsync(db, collection, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> SetAsync(AuthorizedDatabase db, string collection, SetCollectionDescriptionRequest request, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked)
        {
            return blocked;
        }

        var res = await engine.SetCollectionDescriptionAsync(db.EngineKey, collection, request, cancellationToken);
        if (res is CollectionDefinition)
        {
            purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
            await audit.RecordAsync(
                HttpContext,
                db.Project.Id,
                AuditActions.CollectionDescriptionSet,
                AuditTargets.Collection,
                $"{db.Database.Name}/{collection}");
        }

        return SchemaChangeResults.Map(res);
    }
}
