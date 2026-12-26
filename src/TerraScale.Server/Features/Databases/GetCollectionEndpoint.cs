using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class GetCollectionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, TenantReadView reads) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}");
        Alias("/databases/{database}/collections/{collection}");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Get collection");
        Description("Returns a collection's description, mode, fields, relations and indexes. Requires the read scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
            {
                ApiServiceUnavailable unavailable => unavailable,
                LiveDatabaseRead => Map(await engine.GetCollectionAsync(db.EngineKey, collection, cancellationToken)),
                TemplateDatabaseRead template => Map(template.Collection(collection)),
            },
        };
    }

    private static IResult Map(GetCollectionOutcome res) =>
        res switch
        {
            CollectionDefinition def => Results.Json(def, ServerJson.Options),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
}
