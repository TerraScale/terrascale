using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, ServerConfig config, ReadCacheDependencies cache, TenantReadView reads) : Endpoint<ListDocumentsRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/documents");
        Alias("/databases/{database}/collections/{collection}/documents");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("List documents");
        Description("Lists documents in a collection with optional where filter (shorthand or canonical JSON), comma-separated sort/include/select, and limit/offset or cursor paging. Requires the read scope; honors X-TerraScale-Bookmark for read-your-writes.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(ListDocumentsRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseQuery(request) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                QueryRequest query => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
                {
                    ApiServiceUnavailable unavailable => unavailable,
                    LiveDatabaseRead => await QueryAsync(db, collection, query, cancellationToken),
                    TemplateDatabaseRead template => TemplateReadResults.Query(HttpContext, template.Query(collection, query)),
                },
            },
        };
    }

    private async ValueTask<IResult> QueryAsync(AuthorizedDocumentRead db, string collection, QueryRequest request, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(db.EngineKey, collection, request, cancellationToken);
        return res switch
        {
            QueryResponse resp => FormatSuccess(await cache.TagsAsync(db, collection, cancellationToken, request.Where, request.Include), resp),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult FormatSuccess(string[]? tags, QueryResponse resp)
    {
        HttpContext.Features.Set(new Analytics.DocumentWork(RowsRead: resp.Items.Count));
        if (tags is null)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.Query(resp);
        }

        return DirectJson.CacheableQuery(resp, config, tags);
    }
}
