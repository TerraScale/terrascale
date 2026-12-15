using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CountDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, ServerConfig config, ReadCacheDependencies cache, TenantReadView reads) : Endpoint<CountDocumentsRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/count");
        Alias("/databases/{database}/collections/{collection}/count");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Count documents");
        Description("Counts the documents in a collection, optionally narrowed by a where filter (shorthand such as {\"status\":\"open\"} or canonical JSON). Requires the read scope; honors X-TerraScale-Bookmark for read-your-writes.");
        Produces<CountDocumentsResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CountDocumentsRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseCount(request) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                QueryRequest query => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
                {
                    ApiServiceUnavailable unavailable => unavailable,
                    LiveDatabaseRead => await CountAsync(db, collection, query, cancellationToken),
                    TemplateDatabaseRead template => TemplateReadResults.Count(HttpContext, template.Count(collection, query)),
                },
            },
        };
    }

    private async ValueTask<IResult> CountAsync(AuthorizedDocumentRead db, string collection, QueryRequest query, CancellationToken cancellationToken)
    {
        var res = await engine.CountDocumentsAsync(db.EngineKey, collection, query.Where, cancellationToken);
        return res switch
        {
            long count => FormatSuccess(await cache.TagsAsync(db, collection, cancellationToken, query.Where), count),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult FormatSuccess(string[]? tags, long count)
    {
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: 1);
        if (tags is null)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.Count(count);
        }

        return DirectJson.CacheableCount(count, config, tags);
    }
}
