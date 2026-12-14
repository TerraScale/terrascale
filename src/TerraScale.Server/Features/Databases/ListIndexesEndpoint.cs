using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record IndexListResponse(IReadOnlyList<IndexInfo> Items);

public sealed class ListIndexesEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, TenantReadView reads) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/indexes");
        Alias("/databases/{database}/collections/{collection}/indexes");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("List indexes");
        Description("Lists a collection's secondary indexes. Requires the read scope for API keys.");
        Produces<IndexListResponse>(StatusCodes.Status200OK);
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
                LiveDatabaseRead => Map(await engine.ListIndexesAsync(db.EngineKey, collection, cancellationToken)),
                TemplateDatabaseRead template => Map(template.Indexes(collection)),
            },
        };
    }

    private static IResult Map(ListIndexesOutcome outcome) => outcome switch
    {
        IReadOnlyList<IndexInfo> items => Results.Json(new IndexListResponse(items), ServerJson.Options),
        CollectionNotFound nf => RequestAuth.MapEngineError(nf),
        StorageFailure s => RequestAuth.MapEngineError(s),
    };
}
