using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropRelationEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : EndpointWithoutRequest<IResult>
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
            AuthorizedDatabase db => PlatformGuards.CheckCoreSchemaMutation(db, collection) is { } blocked
                ? blocked
                : SchemaChangeResults.Map(await engine.DropRelationAsync(db.EngineKey, collection, relation, cancellationToken)),
        };
    }
}
