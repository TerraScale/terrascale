using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class GetDocumentEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : Endpoint<GetDocumentRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Get document");
        Description("Returns one document by id. Use include to embed related documents and select to return only some fields. Requires the read scope.");
        Produces<StoredDocument>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(GetDocumentRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        var accessTask = dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        if (accessTask.IsCompletedSuccessfully)
        {
            return HandleAuthorizedAsync(accessTask.Result, request, collection, id, cancellationToken);
        }

        return HandleAfterAccessAsync(accessTask, request, collection, id, cancellationToken);
    }

    private async ValueTask<IResult> HandleAfterAccessAsync(
        ValueTask<DatabaseReadAccessOutcome> pendingAccess,
        GetDocumentRequest request,
        string collection,
        string id,
        CancellationToken cancellationToken) =>
        await HandleAuthorizedAsync(await pendingAccess, request, collection, id, cancellationToken);

    private ValueTask<IResult> HandleAuthorizedAsync(
        DatabaseReadAccessOutcome access,
        GetDocumentRequest request,
        string collection,
        string id,
        CancellationToken cancellationToken) =>
        access switch
        {
            AccessDenied denied => ValueTask.FromResult(RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message)),
            AuthorizedDocumentRead db => DocumentQueryStringParser.ParseRead(request) switch
            {
                DocumentQueryInvalid invalid => ValueTask.FromResult(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message)),
                DocumentReadOptions options => ResolveAndGetAsync(db, request, collection, id, options, cancellationToken),
            },
        };

    private ValueTask<IResult> ResolveAndGetAsync(
        AuthorizedDocumentRead db,
        GetDocumentRequest request,
        string collection,
        string id,
        DocumentReadOptions options,
        CancellationToken cancellationToken)
    {
        var resolveTask = reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken);
        if (resolveTask.IsCompletedSuccessfully)
        {
            return FinishResolveAndGetAsync(resolveTask.Result, db, request, collection, id, options, cancellationToken);
        }

        return ResolveAndGetSlowAsync(resolveTask, db, request, collection, id, options, cancellationToken);
    }

    private async ValueTask<IResult> ResolveAndGetSlowAsync(
        ValueTask<TenantReadOutcome> pendingResolve,
        AuthorizedDocumentRead db,
        GetDocumentRequest request,
        string collection,
        string id,
        DocumentReadOptions options,
        CancellationToken cancellationToken) =>
        await FinishResolveAndGetAsync(await pendingResolve, db, request, collection, id, options, cancellationToken);

    private ValueTask<IResult> FinishResolveAndGetAsync(
        TenantReadOutcome resolved,
        AuthorizedDocumentRead db,
        GetDocumentRequest request,
        string collection,
        string id,
        DocumentReadOptions options,
        CancellationToken cancellationToken) =>
        resolved switch
        {
            ApiServiceUnavailable unavailable => ValueTask.FromResult<IResult>(unavailable),
            LiveDatabaseRead => GetAsync(db, request, collection, id, options, cancellationToken),
            TemplateDatabaseRead template => ValueTask.FromResult(TemplateReadResults.Document(HttpContext, template.Document(collection, id, options))),
        };

    private ValueTask<IResult> GetAsync(
        AuthorizedDocumentRead db,
        GetDocumentRequest request,
        string collection,
        string id,
        DocumentReadOptions options,
        CancellationToken cancellationToken)
    {
        string? queryKey = null;
        var canCache = readCache.IsEnabled
            && engine.IsLocalHot(db.EngineKey)
            && ReadResponseCache.TryBuildGetDocumentQueryKey(request.Include, request.Select, out queryKey);
        var cacheKey = canCache
            ? new ReadCacheKey(ReadCacheKind.GetDocument, db.EngineKey, collection, id, queryKey)
            : default;
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(db.EngineKey) : 0L;
        if (canCache && readCache.TryGet(in cacheKey, writeEpoch, out var hit))
        {
            return ServeCachedAsync(db, collection, id, options, hit, cancellationToken);
        }

        var buf = DirectJson.RentAsyncBuffer();
        var readTask = engine.WriteDocumentJsonAsync(db.EngineKey, collection, id, buf, options.Include, options.Select, cancellationToken);
        if (readTask.IsCompletedSuccessfully)
        {
            return FinishGetSyncOrTagsAsync(db, collection, id, options, canCache, in cacheKey, writeEpoch, readTask.Result, buf, cancellationToken);
        }

        return FinishGetAsync(db, collection, id, options, canCache, cacheKey, writeEpoch, readTask, buf, cancellationToken);
    }

    private ValueTask<IResult> ServeCachedAsync(
        AuthorizedDocumentRead db,
        string collection,
        string id,
        DocumentReadOptions options,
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

        return ServeCachedEdgeAsync(db, collection, id, options, hit, cancellationToken);
    }

    private async ValueTask<IResult> ServeCachedEdgeAsync(
        AuthorizedDocumentRead db,
        string collection,
        string id,
        DocumentReadOptions options,
        ReadCacheEntry hit,
        CancellationToken cancellationToken)
    {
        var tags = await cache.TagsAsync(db, collection, cancellationToken, include: options.Include, id: id);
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

    private async ValueTask<IResult> FinishGetAsync(
        AuthorizedDocumentRead db,
        string collection,
        string id,
        DocumentReadOptions options,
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

        return await FinishGetSyncOrTagsAsync(db, collection, id, options, canCache, in cacheKey, writeEpoch, res, buf, cancellationToken);
    }

    private ValueTask<IResult> FinishGetSyncOrTagsAsync(
        AuthorizedDocumentRead db,
        string collection,
        string id,
        DocumentReadOptions options,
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

            return FinishEdgeCacheableAsync(db, collection, id, options, canCache, cacheKey, writeEpoch, written.ItemCount, buf, cancellationToken);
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
        string id,
        DocumentReadOptions options,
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
            tags = await cache.TagsAsync(db, collection, cancellationToken, include: options.Include, id: id);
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
