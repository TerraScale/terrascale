using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class AddFieldEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<AddFieldRequest, IResult>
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

        var res = await engine.AddFieldAsync(db.EngineKey, collection, field, cancellationToken);
        return res switch
        {
            CollectionDefinition def => Results.Json(def, ServerJson.Options),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
