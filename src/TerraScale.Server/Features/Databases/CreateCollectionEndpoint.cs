using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateCollectionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, DatabaseCatchUp catchUp, AuditStore audit) : Endpoint<CreateCollectionRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections");
        Alias("/databases/{database}/collections");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Create collection");
        Description("Creates a collection with an optional description of up to 500 characters, typed fields, unique constraints and references. Requires the admin scope for API keys.");
        Produces<CollectionDefinition>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await CreateAsync(db, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(AuthorizedDatabase db, CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        if (await catchUp.FindReferencedAsync(db.EngineKey, [request], cancellationToken) is { } undecided)
        {
            return DatabaseCatchUp.Refusal(HttpContext, undecided);
        }

        var res = await engine.CreateCollectionAsync(db.EngineKey, request, cancellationToken);
        return res switch
        {
            CollectionDefinition def => await audit.RecordedAsync(
                HttpContext,
                Results.Json(def, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                db.Project.Id,
                AuditActions.CollectionCreated,
                AuditTargets.Collection,
                $"{db.Database.Name}/{def.Name}"),
            CollectionAlreadyExists ex => RequestAuth.MapEngineError(ex),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
