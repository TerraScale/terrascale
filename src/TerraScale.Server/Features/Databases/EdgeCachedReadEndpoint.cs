using System.Buffers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct EdgeCachedRead<TRequest, TQuery>(
    AuthorizedDocumentRead Db,
    TRequest Request,
    TQuery Query,
    string Collection,
    string Id)
{
    public long ChangesBefore { get; init; }
}

public abstract class EdgeCachedReadEndpoint<TRequest, TQuery>(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    EdgeHandouts handouts,
    TenantReadView reads,
    ReadResponseCache readCache) : Endpoint<TRequest, IResult>
    where TRequest : notnull
{
    protected DocumentEngine Engine => engine;

    protected abstract ReadCacheKind CacheKind { get; }

    protected abstract ValueTask<IResult> ReadAsync(AuthorizedDocumentRead db, TRequest request, CancellationToken cancellationToken);

    protected virtual bool UsesClock(TQuery query) => false;

    protected virtual bool CacheOnFirstRead(TQuery query) => true;

    protected virtual bool TryBuildQueryKey(TRequest request, out string? queryKey) =>
        ReadResponseCache.TryBuildQueryStringKey(HttpContext.Request.QueryString, out queryKey);

    protected abstract ValueTask<DirectJsonReadOutcome> WriteAsync(
        in EdgeCachedRead<TRequest, TQuery> read,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken);

    protected abstract ValueTask<string[]?> TagsAsync(in EdgeCachedRead<TRequest, TQuery> read, CancellationToken cancellationToken);

    protected abstract IResult ReadTemplate(TemplateDatabaseRead snapshot, in EdgeCachedRead<TRequest, TQuery> read);

    public override ValueTask<IResult> HandleAsync(TRequest request, CancellationToken cancellationToken)
    {
        var accessTask = dbAccess.AuthorizeDocumentReadAsync(HttpContext, cancellationToken);
        if (accessTask.IsCompletedSuccessfully)
        {
            return HandleAuthorizedAsync(accessTask.Result, request, cancellationToken);
        }

        return HandleAfterAccessAsync(accessTask, request, cancellationToken);
    }

    private async ValueTask<IResult> HandleAfterAccessAsync(
        ValueTask<DatabaseReadAccessOutcome> pendingAccess,
        TRequest request,
        CancellationToken cancellationToken) =>
        await HandleAuthorizedAsync(await pendingAccess, request, cancellationToken);

    private ValueTask<IResult> HandleAuthorizedAsync(DatabaseReadAccessOutcome access, TRequest request, CancellationToken cancellationToken) =>
        access switch
        {
            AccessDenied denied => ValueTask.FromResult(RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message)),
            AuthorizedDocumentRead db => ReadAsync(db, request, cancellationToken),
        };

    protected static ValueTask<IResult> Invalid(DocumentQueryInvalid invalid) =>
        ValueTask.FromResult(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message));

    protected ValueTask<IResult> ResolveAsync(in EdgeCachedRead<TRequest, TQuery> read, CancellationToken cancellationToken)
    {
        var resolveTask = reads.ResolveAsync(read.Db.Database, read.Db.EngineKey, cancellationToken);
        if (resolveTask.IsCompletedSuccessfully)
        {
            return FinishResolveAsync(resolveTask.Result, in read, cancellationToken);
        }

        return ResolveSlowAsync(resolveTask, read, cancellationToken);
    }

    private async ValueTask<IResult> ResolveSlowAsync(
        ValueTask<TenantReadOutcome> pendingResolve,
        EdgeCachedRead<TRequest, TQuery> read,
        CancellationToken cancellationToken) =>
        await FinishResolveAsync(await pendingResolve, in read, cancellationToken);

    private ValueTask<IResult> FinishResolveAsync(
        TenantReadOutcome resolved,
        in EdgeCachedRead<TRequest, TQuery> read,
        CancellationToken cancellationToken) =>
        resolved switch
        {
            ApiServiceUnavailable unavailable => ValueTask.FromResult<IResult>(unavailable),
            LiveDatabaseRead => ReadLiveAsync(read with { ChangesBefore = handouts.Changes(read.Db.EngineKey) }, cancellationToken),
            TemplateDatabaseRead template => ValueTask.FromResult(ReadTemplate(template, in read)),
        };

    private ValueTask<IResult> ReadLiveAsync(in EdgeCachedRead<TRequest, TQuery> read, CancellationToken cancellationToken)
    {
        var dbKey = read.Db.EngineKey;
        string? queryKey = null;
        var canCache = readCache.IsEnabled && engine.IsLocalHot(dbKey) && !UsesClock(read.Query) && TryBuildQueryKey(read.Request, out queryKey);
        var cacheKey = canCache ? new ReadCacheKey(CacheKind, dbKey, read.Collection, read.Id, queryKey) : default;
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(dbKey) : 0L;
        if (canCache && readCache.TryGet(in cacheKey, writeEpoch, out var hit))
        {
            return ServeCachedAsync(in read, hit, cancellationToken);
        }

        if (canCache && !CacheOnFirstRead(read.Query))
        {
            canCache = readCache.SeenRecently(in cacheKey);
        }

        var buf = DirectJson.RentAsyncBuffer();
        var readTask = WriteAsync(in read, buf, cancellationToken);
        if (readTask.IsCompletedSuccessfully)
        {
            return FinishReadAsync(in read, canCache, in cacheKey, writeEpoch, readTask.Result, buf, cancellationToken);
        }

        return FinishReadSlowAsync(read, canCache, cacheKey, writeEpoch, readTask, buf, cancellationToken);
    }

    private ValueTask<IResult> ServeCachedAsync(
        in EdgeCachedRead<TRequest, TQuery> read,
        ReadCacheEntry hit,
        CancellationToken cancellationToken)
    {
        if (!read.Db.EdgeCacheable)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            return ValueTask.FromResult(ReadResponseCache.RawResult(hit));
        }

        if (hit.CacheTags is { } cachedTags)
        {
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            return ValueTask.FromResult(HandOut(in read, cachedTags) ? ReadResponseCache.CacheableResult(hit, config, cachedTags) : ReadResponseCache.RawResult(hit));
        }

        return ServeCachedEdgeAsync(read, hit, cancellationToken);
    }

    private async ValueTask<IResult> ServeCachedEdgeAsync(
        EdgeCachedRead<TRequest, TQuery> read,
        ReadCacheEntry hit,
        CancellationToken cancellationToken)
    {
        var tags = await TagsAsync(in read, cancellationToken);
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
        if (tags is null || !HandOut(in read, tags))
        {
            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return ReadResponseCache.RawResult(hit);
        }

        if (StillCurrent(read.Db.EngineKey, hit.WriteEpoch))
        {
            hit.SetCacheTags(tags);
        }

        return ReadResponseCache.CacheableResult(hit, config, tags);
    }

    private async ValueTask<IResult> FinishReadSlowAsync(
        EdgeCachedRead<TRequest, TQuery> read,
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

        return await FinishReadAsync(in read, canCache, in cacheKey, writeEpoch, res, buf, cancellationToken);
    }

    private ValueTask<IResult> FinishReadAsync(
        in EdgeCachedRead<TRequest, TQuery> read,
        bool canCache,
        in ReadCacheKey cacheKey,
        long writeEpoch,
        DirectJsonReadOutcome res,
        PooledUtf8Buffer buf,
        CancellationToken cancellationToken)
    {
        if (res is DirectJsonWritten written)
        {
            if (!read.Db.EdgeCacheable)
            {
                if (canCache && StillCurrent(read.Db.EngineKey, writeEpoch))
                {
                    readCache.Set(in cacheKey, buf.WrittenSpan, written.ItemCount, writeEpoch);
                }

                ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: written.ItemCount);
                return ValueTask.FromResult(DirectJson.RawUtf8(buf));
            }

            return FinishEdgeCacheableAsync(read, canCache, cacheKey, writeEpoch, written.ItemCount, buf, cancellationToken);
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
        EdgeCachedRead<TRequest, TQuery> read,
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
            tags = UsesClock(read.Query) ? null : await TagsAsync(in read, cancellationToken);
        }
        catch
        {
            buf.Dispose();
            throw;
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: count);
        if (tags is null || !HandOut(in read, tags))
        {
            if (canCache && StillCurrent(read.Db.EngineKey, writeEpoch))
            {
                readCache.Set(in cacheKey, buf.WrittenSpan, count, writeEpoch);
            }

            ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
            return DirectJson.RawUtf8(buf);
        }

        if (canCache && StillCurrent(read.Db.EngineKey, writeEpoch)
            && readCache.Set(in cacheKey, buf.WrittenSpan, count, writeEpoch, cacheTags: tags) is { } stored)
        {
            buf.Dispose();
            return ReadResponseCache.CacheableResult(stored, config, tags);
        }

        return DirectJson.CacheableRawUtf8(buf, config, tags);
    }

    private bool HandOut(in EdgeCachedRead<TRequest, TQuery> read, string[] tags)
    {
        if (handouts.TryHandOut(read.Db.Database, read.Db.EngineKey, read.ChangesBefore, tags))
        {
            return true;
        }

        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        return false;
    }

    private bool StillCurrent(string dbKey, long writeEpoch) =>
        engine.IsLocalHot(dbKey) && engine.GetDatabaseWriteEpoch(dbKey) == writeEpoch;
}
