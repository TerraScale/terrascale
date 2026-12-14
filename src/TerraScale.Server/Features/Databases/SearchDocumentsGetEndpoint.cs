using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsGetEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, ServerConfig config, ReadCacheDependencies cache, TenantReadView reads) : Endpoint<SearchDocumentsGetRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/search");
        Alias("/databases/{database}/collections/{collection}/search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents");
        Description("Full-text search over a collection's searchable fields with q, ranked by relevance. Combine with a where filter, include and select; page with limit/offset (cursor and sort are rejected). Requires the read scope.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(SearchDocumentsGetRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseSearch(request, HttpContext.Request.Query) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                SearchRequest search => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
                {
                    ApiServiceUnavailable unavailable => unavailable,
                    LiveDatabaseRead => await SearchAsync(db, collection, search, cancellationToken),
                    TemplateDatabaseRead template => TemplateReadResults.Query(HttpContext, template.Search(collection, search)),
                },
            },
        };
    }

    private async ValueTask<IResult> SearchAsync(AuthorizedDocumentRead db, string collection, SearchRequest request, CancellationToken cancellationToken)
    {
        var buf = DirectJson.RentAsyncBuffer();
        var handedOff = false;
        try
        {
            var res = await engine.WriteSearchJsonAsync(db.EngineKey, collection, request, buf, cancellationToken);
            return res switch
            {
                DirectJsonWritten written => HandOffSuccess(written.ItemCount, await cache.TagsAsync(db, collection, cancellationToken, request.Where, request.Include), buf, ref handedOff),
                CollectionNotFound nf => RequestAuth.MapEngineError(nf),
                DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
                EngineValidationFailure v => RequestAuth.MapEngineError(v),
                StorageFailure s => RequestAuth.MapEngineError(s),
            };
        }
        finally
        {
            if (!handedOff)
            {
                buf.Dispose();
            }
        }
    }

    private IResult HandOffSuccess(int count, string[]? tags, PooledUtf8Buffer buf, ref bool handedOff)
    {
        HttpContext.Features.Set(new Analytics.DocumentWork(RowsRead: count));
        if (tags is null)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            var uncached = DirectJson.RawUtf8(buf);
            handedOff = true;
            return uncached;
        }

        var cached = DirectJson.CacheableRawUtf8(buf, config, tags);
        handedOff = true;
        return cached;
    }
}
