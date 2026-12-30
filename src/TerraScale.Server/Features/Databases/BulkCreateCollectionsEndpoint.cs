using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record BulkCreateCollectionsRequest(
    [property: Description("The collections to create, in any order. A Ref field or a relation may name any collection in the list, but Ref fields must not form a circle between different collections.")] IReadOnlyList<CreateCollectionRequest>? Collections,
    [property: Description("Leave a collection that is already there as it is instead of answering 409. Default false.")] bool SkipExisting = false);

public sealed record BulkCreateCollectionsResponse(IReadOnlyList<CollectionDefinition> Created, IReadOnlyList<CollectionDefinition> Existing);

public sealed class BulkCreateCollectionsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, DatabaseCatchUp catchUp, AuditStore audit) : Endpoint<BulkCreateCollectionsRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/bulk/create");
        Alias("/databases/{database}/collections/bulk/create");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("Bulk create collections");
        Description($"Creates 1-{DocumentEngine.MaxCollectionsPerRequest} collections in one transaction: every collection is created or none are. With skipExisting, collections that are already there stay as they are and come back in existing. Requires the admin scope for API keys.");
        Produces<BulkCreateCollectionsResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(BulkCreateCollectionsRequest request, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await CreateAsync(db, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(AuthorizedDatabase db, BulkCreateCollectionsRequest request, CancellationToken cancellationToken)
    {
        if (await catchUp.FindReferencedAsync(db.EngineKey, request.Collections, cancellationToken) is { } undecided)
        {
            return DatabaseCatchUp.Refusal(HttpContext, undecided);
        }

        var res = await engine.CreateCollectionsAsync(db.EngineKey, request.Collections ?? [], request.SkipExisting, cancellationToken);
        return res switch
        {
            CollectionsCreated done => await CreatedAsync(db, done),
            CollectionAlreadyExists exists => RequestAuth.MapEngineError(exists),
            EngineValidationFailure invalid => RequestAuth.MapEngineError(invalid),
            StorageFailure failure => RequestAuth.MapEngineError(failure),
        };
    }

    private async ValueTask<IResult> CreatedAsync(AuthorizedDatabase db, CollectionsCreated done)
    {
        if (done.Created.Count > 0)
        {
            await audit.RecordManyAsync(
                HttpContext,
                db.Project.Id,
                AuditActions.CollectionCreated,
                AuditTargets.Collection,
                [.. done.Created.Select(collection => $"{db.Database.Name}/{collection.Name}")]);
        }

        return Results.Json(new BulkCreateCollectionsResponse(done.Created, done.Existing), ServerJson.Options, statusCode: StatusCodes.Status201Created);
    }
}
