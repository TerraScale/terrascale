using System.Buffers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

internal readonly union BufferedReadOutcome(DirectJsonWritten, IResult);

public abstract class CachedReadEndpoint<TRequest>(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : CachedPostEndpoint<TRequest, DirectJsonReadOutcome>(dbAccess, engine, reads, readCache)
    where TRequest : class
{
    private protected override BufferedReadOutcome Complete(DirectJsonReadOutcome outcome, IBufferWriter<byte> output) =>
        outcome switch
        {
            DirectJsonWritten written => written,
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
}

public abstract class CachedPostEndpoint<TRequest, TOutcome>(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : EndpointWithoutRequest<IResult>
    where TRequest : class
{
    protected DocumentEngine Engine => engine;

    protected abstract ReadCacheKind CacheKind { get; }

    protected abstract ValueTask<TOutcome> WriteAsync(
        string dbKey,
        string collection,
        TRequest request,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken);

    private protected abstract BufferedReadOutcome Complete(TOutcome outcome, IBufferWriter<byte> output);

    protected abstract IResult ReadTemplate(TemplateDatabaseRead snapshot, string collection, TRequest request);

    protected virtual bool UsesClock(TRequest request) => false;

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
            AuthorizedDatabase db => ResolveAndReadAsync(db, collection, cancellationToken),
        };

    private ValueTask<IResult> ResolveAndReadAsync(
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
            LiveDatabaseRead => ReadLiveAsync(db.EngineKey, collection, cancellationToken),
            TemplateDatabaseRead template => ReadTemplateAsync(template, db.EngineKey, collection, cancellationToken),
        };

    private ValueTask<IResult> ReadLiveAsync(string dbKey, string collection, CancellationToken cancellationToken)
    {
        var canCache = readCache.IsEnabled && engine.IsLocalHot(dbKey);
        var writeEpoch = canCache ? engine.GetDatabaseWriteEpoch(dbKey) : 0L;
        var bodyTask = DirectJsonReadRequest.ReadOrCacheAsync<TRequest>(
            HttpContext,
            readCache,
            CacheKind,
            dbKey,
            collection,
            canCache,
            writeEpoch,
            cancellationToken);
        if (bodyTask.IsCompletedSuccessfully)
        {
            return HandleLiveOutcomeAsync(dbKey, collection, writeEpoch, bodyTask.Result, cancellationToken);
        }

        return HandleAfterBodyAsync(dbKey, collection, writeEpoch, bodyTask, cancellationToken);
    }

    private async ValueTask<IResult> HandleAfterBodyAsync(
        string dbKey,
        string collection,
        long writeEpoch,
        ValueTask<DirectJsonReadRequestOutcome<TRequest>> pendingBody,
        CancellationToken cancellationToken) =>
        await HandleLiveOutcomeAsync(dbKey, collection, writeEpoch, await pendingBody, cancellationToken);

    private ValueTask<IResult> HandleLiveOutcomeAsync(
        string dbKey,
        string collection,
        long writeEpoch,
        DirectJsonReadRequestOutcome<TRequest> bodyOutcome,
        CancellationToken cancellationToken)
    {
        if (bodyOutcome.CacheHit is { } hit)
        {
            ReadCacheHeaders.AllowPrivateCache(HttpContext);
            ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: hit.ItemCount);
            return ValueTask.FromResult<IResult>(hit);
        }

        if (bodyOutcome.Error is { } error)
        {
            bodyOutcome.Dispose();
            return ValueTask.FromResult(error);
        }

        return ExecuteAsync(dbKey, collection, writeEpoch, bodyOutcome, cancellationToken);
    }

    private async ValueTask<IResult> ExecuteAsync(
        string dbKey,
        string collection,
        long writeEpoch,
        DirectJsonReadRequestOutcome<TRequest> bodyOutcome,
        CancellationToken cancellationToken)
    {
        using (bodyOutcome)
        {
            var deterministic = !UsesClock(bodyOutcome.Request!);
            var buf = DirectJson.RentAsyncBuffer();
            var handedOff = false;
            try
            {
                var res = await WriteAsync(dbKey, collection, bodyOutcome.Request!, buf, cancellationToken);
                return Complete(res, buf) switch
                {
                    DirectJsonWritten written => HandOffSuccess(dbKey, deterministic, bodyOutcome, writeEpoch, written.ItemCount, buf, ref handedOff),
                    IResult error => error,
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

    private async ValueTask<IResult> ReadTemplateAsync(
        TemplateDatabaseRead template,
        string dbKey,
        string collection,
        CancellationToken cancellationToken)
    {
        using var bodyOutcome = await DirectJsonReadRequest.ReadOrCacheAsync<TRequest>(
            HttpContext,
            readCache,
            CacheKind,
            dbKey,
            collection,
            canCache: false,
            writeEpoch: 0L,
            cancellationToken);
        if (bodyOutcome.Error is { } error)
        {
            return error;
        }

        return ReadTemplate(template, collection, bodyOutcome.Request!);
    }

    private IResult HandOffSuccess(
        string dbKey,
        bool deterministic,
        in DirectJsonReadRequestOutcome<TRequest> bodyOutcome,
        long writeEpoch,
        int count,
        PooledUtf8Buffer buf,
        ref bool handedOff)
    {
        if (deterministic)
        {
            ReadCacheHeaders.AllowPrivateCache(HttpContext);
            if (bodyOutcome.Admission is { } key && engine.IsLocalHot(dbKey) && engine.GetDatabaseWriteEpoch(dbKey) == writeEpoch)
            {
                readCache.SetRaw(in key, bodyOutcome.RawUtf8Span, buf.WrittenSpan, count, writeEpoch);
            }
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: count);
        var result = DirectJson.RawUtf8(buf);
        handedOff = true;
        return result;
    }
}
