using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : Endpoint<ListDocumentsRequest, IResult>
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

    public override ValueTask<IResult> HandleAsync(ListDocumentsRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var accessTask = dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        if (accessTask.IsCompletedSuccessfully)
        {
            return HandleAuthorizedAsync(accessTask.Result, request, collection, cancellationToken);
        }

        return HandleAfterAccessAsync(accessTask, request, collection, cancellationToken);
    }

    private async ValueTask<IResult> HandleAfterAccessAsync(
        ValueTask<DatabaseReadAccessOutcome> pendingAccess,
        ListDocumentsRequest request,
        string collection,
        CancellationToken cancellationToken) =>
        await HandleAuthorizedAsync(await pendingAccess, request, collection, cancellationToken);

    private ValueTask<IResult> HandleAuthorizedAsync(
        DatabaseReadAccessOutcome access,
        ListDocumentsRequest request,
        string collection,
        CancellationToken cancellationToken) =>
        access switch
        {
            AccessDenied denied => ValueTask.FromResult(RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message)),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseQuery(request) switch
            {
                DocumentQueryInvalid invalid => ValueTask.FromResult(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message)),
                QueryRequest query => ResolveAndQueryAsync(db, collection, query, cancellationToken),
            },
        };

    private ValueTask<IResult> ResolveAndQueryAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest query,
        CancellationToken cancellationToken)
    {
        var resolveTask = reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken);
        if (resolveTask.IsCompletedSuccessfully)
        {
            return FinishResolveAndQueryAsync(resolveTask.Result, db, collection, query, cancellationToken);
        }

        return ResolveAndQuerySlowAsync(resolveTask, db, collection, query, cancellationToken);
    }

    private async ValueTask<IResult> ResolveAndQuerySlowAsync(
        ValueTask<TenantReadOutcome> pendingResolve,
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest query,
        CancellationToken cancellationToken) =>
        await FinishResolveAndQueryAsync(await pendingResolve, db, collection, query, cancellationToken);

    private ValueTask<IResult> FinishResolveAndQueryAsync(
        TenantReadOutcome resolved,
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest query,
        CancellationToken cancellationToken) =>
        resolved switch
        {
            ApiServiceUnavailable unavailable => ValueTask.FromResult<IResult>(unavailable),
            LiveDatabaseRead => QueryAsync(db, collection, query, cancellationToken),
            TemplateDatabaseRead template => ValueTask.FromResult(TemplateReadResults.Query(HttpContext, template.Query(collection, query))),
        };

    private ValueTask<IResult> QueryAsync(AuthorizedDocumentRead db, string collection, QueryRequest request, CancellationToken cancellationToken)
    {
        string? queryKey = null;
        var canCache = readCache.IsEnabled
            && engine.IsLocalHot(db.EngineKey)
            && ReadResponseCache.TryBuildQueryStringKey(HttpContext.Request.QueryString, out queryKey);
        var cacheKey = canCache
            ? new ReadCacheKey(ReadCacheKind.ListDocuments, db.EngineKey, collection, string.Empty, queryKey)
            : default;
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(db.EngineKey) : 0L;
        if (canCache && readCache.TryGet(in cacheKey, writeEpoch, out var hit))
        {
            return ServeCachedAsync(db, collection, request, hit, cancellationToken);
        }

        var buf = DirectJson.RentAsyncBuffer();
        var readTask = engine.WriteQueryJsonAsync(db.EngineKey, collection, request, buf, cancellationToken);
        if (readTask.IsCompletedSuccessfully)
        {
            return FinishQuerySyncOrTagsAsync(db, collection, request, canCache, in cacheKey, writeEpoch, readTask.Result, buf, cancellationToken);
        }

        return FinishQueryAsync(db, collection, request, canCache, cacheKey, writeEpoch, readTask, buf, cancellationToken);
    }

    private ValueTask<IResult> ServeCachedAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest request,
        ReadCacheEntry hit,
        CancellationToken cancellationToken)
    {
        if (!db.EdgeCacheable)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            return ValueTask.FromResult(ReadResponseCache.RawResult(hit));
        }

        if (hit.CacheTags is { } cachedTags)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            return ValueTask.FromResult(ReadResponseCache.CacheableResult(hit, config, cachedTags));
        }

        return ServeCachedEdgeAsync(db, collection, request, hit, cancellationToken);
    }

    private async ValueTask<IResult> ServeCachedEdgeAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest request,
        ReadCacheEntry hit,
        CancellationToken cancellationToken)
    {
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

    private async ValueTask<IResult> FinishQueryAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest request,
        bool canCache,
        ReadCacheKey cacheKey,
        long writeEpoch,
        ValueTask<DirectJsonReadOutcome> pendingRead,
        PooledUtf8Buffer buf,
        CancellationToken cancellationToken)
    {
        DirectJsonReadOutcome res;
        try
        {
            res = await pendingRead;
        }
        catch
        {
            buf.Dispose();
            throw;
        }

        return await FinishQuerySyncOrTagsAsync(db, collection, request, canCache, in cacheKey, writeEpoch, res, buf, cancellationToken);
    }

    private ValueTask<IResult> FinishQuerySyncOrTagsAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest request,
        bool canCache,
        in ReadCacheKey cacheKey,
        long writeEpoch,
        DirectJsonReadOutcome res,
        PooledUtf8Buffer buf,
        CancellationToken cancellationToken)
    {
        if (res is DirectJsonWritten written)
        {
            if (!db.EdgeCacheable)
            {
                if (canCache && engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch)
                {
                    readCache.Set(in cacheKey, buf.WrittenSpan, written.ItemCount, writeEpoch);
                }

                ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: written.ItemCount);
                return ValueTask.FromResult(DirectJson.RawUtf8(buf));
            }

            return FinishEdgeCacheableAsync(db, collection, request, canCache, cacheKey, writeEpoch, written.ItemCount, buf, cancellationToken);
        }

        buf.Dispose();
        return ValueTask.FromResult(res switch
        {
            DirectJsonWritten => throw new InvalidOperationException(),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        });
    }

    private async ValueTask<IResult> FinishEdgeCacheableAsync(
        AuthorizedDocumentRead db,
        string collection,
        QueryRequest request,
        bool canCache,
        ReadCacheKey cacheKey,
        long writeEpoch,
        int count,
        PooledUtf8Buffer buf,
        CancellationToken cancellationToken)
    {
        string[]? tags;
        try
        {
            tags = await cache.TagsAsync(db, collection, cancellationToken, request.Where, request.Include);
        }
        catch
        {
            buf.Dispose();
            throw;
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: count);
        if (tags is null)
        {
            if (canCache && engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch)
            {
                readCache.Set(in cacheKey, buf.WrittenSpan, count, writeEpoch);
            }

            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.RawUtf8(buf);
        }

        if (canCache && engine.IsLocalHot(db.EngineKey) && engine.GetDatabaseWriteEpoch(db.EngineKey) == writeEpoch
            && readCache.Set(in cacheKey, buf.WrittenSpan, count, writeEpoch, cacheTags: tags) is { } stored)
        {
            buf.Dispose();
            return ReadResponseCache.CacheableResult(stored, config, tags);
        }

        return DirectJson.CacheableRawUtf8(buf, config, tags);
    }
}
