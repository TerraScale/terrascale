using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : Endpoint<SearchRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/search");
        Alias("/databases/{database}/collections/{collection}/search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents (body)");
        Description("Full-text search with a JSON body: query, optional where filter, include, select and limit/offset. Results are ranked by relevance. Requires the read scope for API keys.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
            {
                ApiServiceUnavailable unavailable => unavailable,
                LiveDatabaseRead => await SearchAsync(db.EngineKey, collection, request, cancellationToken),
                TemplateDatabaseRead template => TemplateReadResults.Query(HttpContext, template.Search(collection, request)),
            },
        };
    }

    private async ValueTask<IResult> SearchAsync(string dbKey, string collection, SearchRequest request, CancellationToken cancellationToken)
    {
        string? queryKey = null;
        var canCache = readCache.IsEnabled
            && engine.IsLocalHot(dbKey)
            && ReadResponseCache.TryBuildJsonRequestKey(request, out queryKey);
        var cacheKey = canCache
            ? new ReadCacheKey(ReadCacheKind.SearchPost, dbKey, collection, string.Empty, queryKey)
            : default;
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(dbKey) : 0L;
        if (canCache && readCache.TryGet(in cacheKey, writeEpoch, out var hit))
        {
            HttpContext.Features.Set(new Analytics.DocumentWork(RowsRead: hit.ItemCount));
            return ReadResponseCache.RawResult(hit);
        }

        var buf = DirectJson.RentAsyncBuffer();
        var handedOff = false;
        try
        {
            var res = await engine.WriteSearchJsonAsync(dbKey, collection, request, buf, cancellationToken);
            return res switch
            {
                DirectJsonWritten written => HandOffSuccess(dbKey, canCache, in cacheKey, writeEpoch, written.ItemCount, buf, ref handedOff),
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

    private IResult HandOffSuccess(
        string dbKey,
        bool canCache,
        in ReadCacheKey cacheKey,
        long writeEpoch,
        int count,
        PooledUtf8Buffer buf,
        ref bool handedOff)
    {
        if (canCache && engine.IsLocalHot(dbKey) && engine.GetDatabaseWriteEpoch(dbKey) == writeEpoch)
        {
            readCache.Set(in cacheKey, buf.WrittenSpan, count, writeEpoch);
        }

        HttpContext.Features.Set(new Analytics.DocumentWork(RowsRead: count));
        var result = DirectJson.RawUtf8(buf);
        handedOff = true;
        return result;
    }
}
