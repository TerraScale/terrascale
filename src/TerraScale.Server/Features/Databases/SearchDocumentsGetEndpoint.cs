using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsGetEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : Endpoint<SearchDocumentsGetRequest, IResult>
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
        string? queryKey = null;
        var canCache = readCache.IsEnabled
            && engine.IsLocalHot(db.EngineKey)
            && ReadResponseCache.TryBuildQueryStringKey(HttpContext.Request.QueryString, out queryKey);
        var cacheKey = canCache
            ? new ReadCacheKey(ReadCacheKind.SearchGet, db.EngineKey, collection, string.Empty, queryKey)
            : default;
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(db.EngineKey) : 0L;
        if (canCache && readCache.TryGet(in cacheKey, writeEpoch, out var hit))
        {
            return await ServeCachedAsync(db, collection, request, hit, cancellationToken);
        }

        var buf = DirectJson.RentAsyncBuffer();
        var handedOff = false;
        try
        {
            var res = await engine.WriteSearchJsonAsync(db.EngineKey, collection, request, buf, cancellationToken);
            if (res is DirectJsonWritten written)
            {
                if (!db.EdgeCacheable)
                {
                    if (canCache && engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch)
                    {
                        readCache.Set(in cacheKey, buf.WrittenSpan, written.ItemCount, writeEpoch);
                    }

                    ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: written.ItemCount);
                    ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
                    var uncached = DirectJson.RawUtf8(buf);
                    handedOff = true;
                    return uncached;
                }

                var tags = await cache.TagsAsync(db, collection, cancellationToken, request.Where, request.Include);
                return HandOffEdgeSuccess(db, canCache, in cacheKey, writeEpoch, written.ItemCount, tags, buf, ref handedOff);
            }

            return res switch
            {
                DirectJsonWritten => throw new InvalidOperationException(),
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

    private async ValueTask<IResult> ServeCachedAsync(
        AuthorizedDocumentRead db,
        string collection,
        SearchRequest request,
        ReadCacheEntry hit,
        CancellationToken cancellationToken)
    {
        if (!db.EdgeCacheable)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return ReadResponseCache.RawResult(hit);
        }

        if (hit.CacheTags is { } cachedTags)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            return ReadResponseCache.CacheableResult(hit, config, cachedTags);
        }

        var tags = await cache.TagsAsync(db, collection, cancellationToken, request.Where, request.Include);
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
        if (tags is null)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return ReadResponseCache.RawResult(hit);
        }

        if (engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == hit.WriteEpoch)
        {
            hit.SetCacheTags(tags);
        }

        return ReadResponseCache.CacheableResult(hit, config, tags);
    }

    private IResult HandOffEdgeSuccess(
        AuthorizedDocumentRead db,
        bool canCache,
        in ReadCacheKey cacheKey,
        long writeEpoch,
        int count,
        string[]? tags,
        PooledUtf8Buffer buf,
        ref bool handedOff)
    {
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: count);
        if (tags is null)
        {
            if (canCache && engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch)
            {
                readCache.Set(in cacheKey, buf.WrittenSpan, count, writeEpoch);
            }

            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            var uncached = DirectJson.RawUtf8(buf);
            handedOff = true;
            return uncached;
        }

        if (canCache && engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch
            && readCache.Set(in cacheKey, buf.WrittenSpan, count, writeEpoch, cacheTags: tags) is { } stored)
        {
            return ReadResponseCache.CacheableResult(stored, config, tags);
        }

        var cached = DirectJson.CacheableRawUtf8(buf, config, tags);
        handedOff = true;
        return cached;
    }
}
