using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateCollectionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<CreateCollectionRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections");
        Alias("/databases/{database}/collections");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Create collection");
        Description("Creates a schemaless or schema-full collection with typed fields, unique constraints and references. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await CreateAsync(db.EngineKey, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string dbKey, CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var res = await engine.CreateCollectionAsync(dbKey, request, cancellationToken);
        return res switch
        {
            CollectionDefinition def => Results.Json(def, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            CollectionAlreadyExists ex => RequestAuth.MapEngineError(ex),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
