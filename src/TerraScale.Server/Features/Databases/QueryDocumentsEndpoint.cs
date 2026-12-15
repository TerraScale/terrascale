using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class QueryDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : Endpoint<QueryRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/query");
        Alias("/databases/{database}/collections/{collection}/query");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Query documents");
        Description("Queries documents with a JSON body: where filter (shorthand or canonical), sort, include, select and limit/offset or cursor paging. Requires the read scope for API keys.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
            {
                ApiServiceUnavailable unavailable => unavailable,
                LiveDatabaseRead => await QueryAsync(db.EngineKey, collection, request, cancellationToken),
                TemplateDatabaseRead template => TemplateReadResults.Query(HttpContext, template.Query(collection, request)),
            },
        };
    }

    private async ValueTask<IResult> QueryAsync(string dbKey, string collection, QueryRequest request, CancellationToken cancellationToken)
    {
        string? queryKey = null;
        var canCache = readCache.IsEnabled
            && engine.IsLocalHot(dbKey)
            && ReadResponseCache.TryBuildJsonRequestKey(request, out queryKey);
        var cacheKey = canCache
            ? new ReadCacheKey(ReadCacheKind.QueryPost, dbKey, collection, string.Empty, queryKey)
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
            var res = await engine.WriteQueryJsonAsync(dbKey, collection, request, buf, cancellationToken);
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
