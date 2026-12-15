using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/search");
        Alias("/databases/{database}/collections/{collection}/search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents (body)");
        Description("Full-text search with a JSON body: query, optional where filter, include, select and limit/offset. Results are ranked by relevance. Requires the read scope for API keys.");
        Accepts<SearchRequest>("application/json");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var accessTask = dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        if (accessTask.IsCompletedSuccessfully)
        {
            return HandleAuthorizedAsync(accessTask.Result, collection, cancellationToken);
        }

        return HandleAfterAccessAsync(accessTask, collection, cancellationToken);
    }

    private async ValueTask<IResult> HandleAfterAccessAsync(
        ValueTask<DatabaseAccessOutcome> pendingAccess,
        string collection,
        CancellationToken cancellationToken) =>
        await HandleAuthorizedAsync(await pendingAccess, collection, cancellationToken);

    private ValueTask<IResult> HandleAuthorizedAsync(
        DatabaseAccessOutcome access,
        string collection,
        CancellationToken cancellationToken) =>
        access switch
        {
            AccessDenied denied => ValueTask.FromResult(RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message)),
            AuthorizedDatabase db => ResolveAndSearchAsync(db, collection, cancellationToken),
        };

    private ValueTask<IResult> ResolveAndSearchAsync(
        AuthorizedDatabase db,
        string collection,
        CancellationToken cancellationToken)
    {
        var resolveTask = reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken);
        if (resolveTask.IsCompletedSuccessfully)
        {
            return FinishResolveAsync(resolveTask.Result, db, collection, cancellationToken);
        }

        return ResolveSlowAsync(resolveTask, db, collection, cancellationToken);
    }

    private async ValueTask<IResult> ResolveSlowAsync(
        ValueTask<TenantReadOutcome> pendingResolve,
        AuthorizedDatabase db,
        string collection,
        CancellationToken cancellationToken) =>
        await FinishResolveAsync(await pendingResolve, db, collection, cancellationToken);

    private ValueTask<IResult> FinishResolveAsync(
        TenantReadOutcome resolved,
        AuthorizedDatabase db,
        string collection,
        CancellationToken cancellationToken) =>
        resolved switch
        {
            ApiServiceUnavailable unavailable => ValueTask.FromResult<IResult>(unavailable),
            LiveDatabaseRead => ReadAndSearchAsync(db.EngineKey, collection, cancellationToken),
            TemplateDatabaseRead template => SearchTemplateAsync(template, db.EngineKey, collection, cancellationToken),
        };

    private ValueTask<IResult> ReadAndSearchAsync(string dbKey, string collection, CancellationToken cancellationToken)
    {
        var canCache = readCache.IsEnabled && engine.IsLocalHot(dbKey);
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(dbKey) : 0L;
        var bodyTask = DirectJsonReadRequest.ReadOrCacheAsync<SearchRequest>(
            HttpContext,
            readCache,
            ReadCacheKind.SearchPost,
            dbKey,
            collection,
            canCache,
            writeEpoch,
            cancellationToken);
        if (bodyTask.IsCompletedSuccessfully)
        {
            return HandleLiveOutcomeAsync(dbKey, collection, canCache, writeEpoch, bodyTask.Result, cancellationToken);
        }

        return HandleAfterBodyAsync(dbKey, collection, canCache, writeEpoch, bodyTask, cancellationToken);
    }

    private async ValueTask<IResult> HandleAfterBodyAsync(
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch,
        ValueTask<DirectJsonReadRequestOutcome<SearchRequest>> pendingBody,
        CancellationToken cancellationToken) =>
        await HandleLiveOutcomeAsync(dbKey, collection, canCache, writeEpoch, await pendingBody, cancellationToken);

    private ValueTask<IResult> HandleLiveOutcomeAsync(
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch,
        DirectJsonReadRequestOutcome<SearchRequest> bodyOutcome,
        CancellationToken cancellationToken)
    {
        if (bodyOutcome.CacheHit is { } hit)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            return ValueTask.FromResult<IResult>(hit);
        }

        if (bodyOutcome.Error is { } error)
        {
            bodyOutcome.Dispose();
            return ValueTask.FromResult(error);
        }

        return ExecuteSearchAsync(dbKey, collection, canCache, writeEpoch, bodyOutcome, cancellationToken);
    }

    private async ValueTask<IResult> ExecuteSearchAsync(
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch,
        DirectJsonReadRequestOutcome<SearchRequest> bodyOutcome,
        CancellationToken cancellationToken)
    {
        using (bodyOutcome)
        {
            var buf = DirectJson.RentAsyncBuffer();
            var handedOff = false;
            try
            {
                var res = await engine.WriteSearchJsonAsync(dbKey, collection, bodyOutcome.Request!, buf, cancellationToken);
                return res switch
                {
                    DirectJsonWritten written => HandOffSuccess(dbKey, collection, canCache, bodyOutcome, writeEpoch, written.ItemCount, buf, ref handedOff),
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
    }

    private async ValueTask<IResult> SearchTemplateAsync(
        TemplateDatabaseRead template,
        string dbKey,
        string collection,
        CancellationToken cancellationToken)
    {
        using var bodyOutcome = await DirectJsonReadRequest.ReadOrCacheAsync<SearchRequest>(
            HttpContext,
            readCache,
            ReadCacheKind.SearchPost,
            dbKey,
            collection,
            canCache: false,
            writeEpoch: 0L,
            cancellationToken);
        if (bodyOutcome.Error is { } error)
        {
            return error;
        }

        return TemplateReadResults.Query(HttpContext, template.Search(collection, bodyOutcome.Request!));
    }

    private IResult HandOffSuccess(
        string dbKey,
        string collection,
        bool canCache,
        in DirectJsonReadRequestOutcome<SearchRequest> bodyOutcome,
        long writeEpoch,
        int count,
        PooledUtf8Buffer buf,
        ref bool handedOff)
    {
        if (canCache
            && bodyOutcome.HasCacheableRawUtf8
            && engine.IsLocalHot(dbKey)
            && engine.GetDatabaseWriteEpoch(dbKey) == writeEpoch)
        {
            readCache.SetRaw(ReadCacheKind.SearchPost, dbKey, collection, bodyOutcome.RawUtf8Span, buf.WrittenSpan, count, writeEpoch);
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: count);
        var result = DirectJson.RawUtf8(buf);
        handedOff = true;
        return result;
    }
}
