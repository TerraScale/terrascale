using System.Buffers.Text;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CountDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : Endpoint<CountDocumentsRequest, IResult>
{
    private static ReadOnlySpan<byte> CountPrefixUtf8 => "{\"count\":"u8;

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
        string? queryKey = null;
        var canCache = readCache.IsEnabled
            && engine.IsLocalHot(db.EngineKey)
            && ReadResponseCache.TryBuildQueryStringKey(HttpContext.Request.QueryString, out queryKey);
        var cacheKey = canCache
            ? new ReadCacheKey(ReadCacheKind.Count, db.EngineKey, collection, string.Empty, queryKey)
            : default;
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(db.EngineKey) : 0L;
        if (canCache && readCache.TryGet(in cacheKey, writeEpoch, out var hit))
        {
            return await ServeCachedAsync(db, collection, query, hit, cancellationToken);
        }

        var res = await engine.CountDocumentsAsync(db.EngineKey, collection, query.Where, cancellationToken);
        return res switch
        {
            long count => await FinishCountAsync(db, collection, query, canCache, cacheKey, writeEpoch, count, cancellationToken),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private async ValueTask<IResult> ServeCachedAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest query,
        ReadCacheEntry hit,
        CancellationToken cancellationToken)
    {
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: 1);
        if (!db.EdgeCacheable)
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return ReadResponseCache.RawResult(hit);
        }

        if (hit.CacheTags is { } cachedTags)
        {
            return ReadResponseCache.CacheableResult(hit, config, cachedTags);
        }

        var tags = await cache.TagsAsync(db, collection, cancellationToken, query.Where);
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

    private async ValueTask<IResult> FinishCountAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest query,
        bool canCache,
        ReadCacheKey cacheKey,
        long writeEpoch,
        long count,
        CancellationToken cancellationToken)
    {
        if (!db.EdgeCacheable)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: 1);
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            if (canCache
                && engine.IsLocalHot(db.EngineKey)
                && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch
                && StoreCountEntry(in cacheKey, count, writeEpoch, tags: null) is { } stored)
            {
                return ReadResponseCache.RawResult(stored);
            }

            return DirectJson.Count(count);
        }

        var tags = await cache.TagsAsync(db, collection, cancellationToken, query.Where);
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: 1);
        if (tags is null)
        {
            if (canCache && engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch)
            {
                StoreCountEntry(in cacheKey, count, writeEpoch, tags: null);
            }

            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.Count(count);
        }

        if (canCache
            && engine.IsLocalHot(db.EngineKey)
            && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch
            && StoreCountEntry(in cacheKey, count, writeEpoch, tags) is { } cached)
        {
            return ReadResponseCache.CacheableResult(cached, config, tags);
        }

        return DirectJson.CacheableCount(count, config, tags);
    }

    private ReadCacheEntry? StoreCountEntry(in ReadCacheKey cacheKey, long count, long writeEpoch, string[]? tags)
    {
        Span<byte> payload = stackalloc byte[48];
        CountPrefixUtf8.CopyTo(payload);
        var pos = CountPrefixUtf8.Length;
        if (!Utf8Formatter.TryFormat(count, payload[pos..], out var written))
        {
            return null;
        }

        pos += written;
        payload[pos++] = (byte)'}';
        return readCache.Set(in cacheKey, payload[..pos], itemCount: 1, writeEpoch, cacheTags: tags);
    }
}
