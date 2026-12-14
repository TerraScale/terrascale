using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListCollectionsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, TenantReadView reads) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections");
        Alias("/databases/{database}/collections");
        AuthenticateInHandler();
        Tags("Collections");
        Summary("List collections");
        Description("Lists the collections in a database. Requires the read scope for API keys.");
        Produces<CollectionListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
            {
                ApiServiceUnavailable unavailable => unavailable,
                LiveDatabaseRead => await ListAsync(db.EngineKey, cancellationToken),
                TemplateDatabaseRead template => Results.Json(new CollectionListResponse(template.Collections), ServerJson.Options),
            },
        };
    }

    private async ValueTask<IResult> ListAsync(string dbKey, CancellationToken cancellationToken)
    {
        var res = await engine.ListCollectionsAsync(dbKey, cancellationToken);
        return res switch
        {
            IReadOnlyList<CollectionDefinition> items => Results.Json(new CollectionListResponse(items), ServerJson.Options),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
