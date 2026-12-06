using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DropFieldEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : EndpointWithoutRequest<IResult>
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
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var field = DatabaseAccess.RouteValue(HttpContext, "field");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => SchemaChangeResults.Map(await engine.DropFieldAsync(db.EngineKey, collection, field, cancellationToken)),
        };
    }
}
