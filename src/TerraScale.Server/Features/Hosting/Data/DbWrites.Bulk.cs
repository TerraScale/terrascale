using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class DbWrites
{
    public const int MaxBulkInsertDocuments = BulkInsertEndpoint.MaxDocuments;

    public ValueTask<HostCallResult> BulkInsertAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (CheckPayloadSize(request, LargeWrites.MaxBodyBytes, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        if (!TryReadBulkInsertItems(request.Meta, out var payloads, out var items, out var payloadBytes, out var itemsError))
        {
            return ValueTask.FromResult<HostCallResult>(itemsError!);
        }

        var reserved = false;
        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: true, IsDelete: false, Collection: collection),
            async (ctx, ct) =>
            {
                if (!reserved)
                {
                    if (!ctx.Batch.TryReserve(payloads!.Length))
                    {
                        return AppDataWriteResult.Failed(ctx.Batch.ExceededFailure());
                    }

                    reserved = true;
                }

                var turnOutcome = await turns.EnterAsync(ctx.Target.Database.ProjectId, payloads!.Length, ct).ConfigureAwait(false);
                return turnOutcome switch
                {
                    LargeWriteBusy busy => AppDataWriteResult.Failed(MapLargeWriteBusy(busy, ct)),
                    LargeWriteTurn turn => await ExecuteBulkInsertInTurnAsync(ctx, turn, collection, payloads, items!, payloadBytes, ct).ConfigureAwait(false),
                };
            },
            cancellationToken);
    }

    public ValueTask<HostCallResult> BulkUpdateAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (CheckPayloadSize(request, LargeWrites.MaxBodyBytes, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        if (!TryReadRequiredFilter(request.Meta, out var where, out var whereError))
        {
            return ValueTask.FromResult<HostCallResult>(whereError!);
        }

        if (!TryReadObjectProperty(request.Meta, "data", out var data, out var dataError))
        {
            return ValueTask.FromResult<HostCallResult>(dataError!);
        }

        var bulkRequest = new BulkUpdateRequest(where, data);
        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: true, IsDelete: false, Collection: collection),
            async (ctx, ct) =>
            {
                var outcome = await ctx.Engine.UpdateManyAsync(ctx.Target.EngineKey, collection, bulkRequest, ctx.Batch.TryReserve, ct).ConfigureAwait(false);
                return await MapBulkWriteOutcomeAsync(ctx, collection, data, isDelete: false, outcome, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public ValueTask<HostCallResult> BulkDeleteAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (CheckPayloadSize(request, LargeWrites.MaxBodyBytes, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        if (!TryReadRequiredFilter(request.Meta, out var where, out var whereError))
        {
            return ValueTask.FromResult<HostCallResult>(whereError!);
        }

        var bulkRequest = new BulkDeleteRequest(where);
        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: true, IsDelete: true, Collection: collection),
            async (ctx, ct) =>
            {
                var outcome = await ctx.Engine.DeleteManyAsync(ctx.Target.EngineKey, collection, bulkRequest, ctx.Batch.TryReserve, ct).ConfigureAwait(false);
                return await MapBulkWriteOutcomeAsync(ctx, collection, payload: null, isDelete: true, outcome, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private async ValueTask<AppDataWriteResult> ExecuteBulkInsertInTurnAsync(
        AppDataWriteContext ctx,
        LargeWriteTurn turn,
        string collection,
        ReadOnlyMemory<byte>[] payloads,
        JsonElement[] items,
        long payloadBytes,
        CancellationToken cancellationToken)
    {
        using (turn)
        {
            var trace = new TransactionTrace
            {
                Limited = payloads.Length > DocumentEngine.InternalBatchOperations || payloadBytes > RequestBodyLimits.GlobalBytes,
            };
            var outcome = await ctx.Engine.InsertBatchUtf8Async(ctx.Target.EngineKey, collection, payloads, trace, cancellationToken).ConfigureAwait(false);
            return outcome switch
            {
                TransactionResponse response => CompleteBulkInsert(ctx, collection, response, cancellationToken),
                CollectionNotFound missing => AppDataWriteResult.CollectionMissing(missing.Name),
                DocumentNotFound missing => AppDataWriteResult.Failed(MapDocumentNotFound(missing, trace.Operation)),
                EngineValidationFailure invalid => AppDataWriteResult.Failed(MapValidation(invalid, trace.Operation)),
                UniqueConstraintFailure unique => AppDataWriteResult.Failed(MapUnique(unique, trace.Operation)),
                ForeignKeyFailure fk => AppDataWriteResult.Failed(await MapForeignKeyAsync(
                    ctx.Engine,
                    ctx.Target.EngineKey,
                    collection,
                    documentId: null,
                    payload: trace.Operation is int index && index >= 0 && index < items.Length ? items[index] : null,
                    isDelete: false,
                    fk,
                    trace.Operation,
                    cancellationToken).ConfigureAwait(false)),
                StorageFailure storage => AppDataWriteResult.Failed(MapStorage(storage, trace.Operation)),
            };
        }
    }

    private AppDataWriteResult CompleteBulkInsert(
        AppDataWriteContext ctx,
        string collection,
        TransactionResponse response,
        CancellationToken cancellationToken)
    {
        var count = response.Results.Count;
        ctx.Batch.Commit(count);
        var purge = AppDataPurgeTarget.WholeCollection(collection);
        if (cancellationToken.IsCancellationRequested)
        {
            EnqueuePurgesDirect(purgeQueue, ctx.Target, [purge]);
            return AppDataWriteResult.Failed(HostFailure.Timeout(), operations: count);
        }

        var ids = new string[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = response.Results[i].Id;
        }

        var result = AppDataAccess.ToJsonElement(new BulkInsertPayload(count, ids), out var bytesOut);
        return AppDataWriteResult.Ok(result, rowsWritten: count, bytesOut: bytesOut, purges: [purge], operations: count);
    }

    private ValueTask<AppDataWriteResult> MapBulkWriteOutcomeAsync(
        AppDataWriteContext ctx,
        string collection,
        JsonElement? payload,
        bool isDelete,
        BulkWriteOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        BulkWriteResponse response => ValueTask.FromResult(CompleteBulkCount(ctx, collection, response, cancellationToken)),
        BulkWriteLimitExceeded => ValueTask.FromResult(AppDataWriteResult.Failed(ctx.Batch.ExceededFailure())),
        CollectionNotFound missing => ValueTask.FromResult(AppDataWriteResult.CollectionMissing(missing.Name)),
        EngineValidationFailure invalid => ValueTask.FromResult(AppDataWriteResult.Failed(MapValidation(invalid))),
        UniqueConstraintFailure unique => ValueTask.FromResult(AppDataWriteResult.Failed(MapUnique(unique))),
        ForeignKeyFailure fk => MapForeignKeyFailedAsync(ctx.Engine, ctx.Target.EngineKey, collection, documentId: null, payload, isDelete, fk, operationIndex: null, cancellationToken),
        StorageFailure storage => ValueTask.FromResult(AppDataWriteResult.Failed(MapStorage(storage))),
    };

    private AppDataWriteResult CompleteBulkCount(
        AppDataWriteContext ctx,
        string collection,
        BulkWriteResponse response,
        CancellationToken cancellationToken)
    {
        var affected = response.Affected;
        IReadOnlyList<AppDataPurgeTarget>? purges = null;
        if (affected > 0)
        {
            ctx.Batch.Commit(affected);
            purges = [AppDataPurgeTarget.WholeCollection(collection)];
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (purges is not null)
            {
                EnqueuePurgesDirect(purgeQueue, ctx.Target, purges);
            }

            return AppDataWriteResult.Failed(HostFailure.Timeout(), operations: affected);
        }

        var result = AppDataAccess.ToJsonElement(new BulkCountPayload(affected), out var bytesOut);
        return AppDataWriteResult.Ok(result, rowsWritten: affected, bytesOut: bytesOut, purges: purges, operations: affected);
    }

    private static bool TryReadBulkInsertItems(
        JsonElement meta,
        out ReadOnlyMemory<byte>[]? payloads,
        out JsonElement[]? items,
        out long totalBytes,
        out HostFailure? error)
    {
        payloads = null;
        items = null;
        totalBytes = 0;

        if (!meta.TryGetProperty("items", out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            error = HostFailure.Invalid("items must be an array of JSON objects.");
            return false;
        }

        var count = prop.GetArrayLength();
        if (count == 0)
        {
            error = HostFailure.Invalid("items must contain at least 1 document.");
            return false;
        }

        if (count > MaxBulkInsertDocuments)
        {
            error = HostFailure.Limit($"bulkInsert accepts at most {MaxBulkInsertDocuments} items.");
            return false;
        }

        var rawPayloads = new ReadOnlyMemory<byte>[count];
        var elements = new JsonElement[count];
        var index = 0;
        long bytes = 0;
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = HostFailure.Invalid($"items[{index}] must be a JSON object.");
                return false;
            }

            var utf8 = JsonMarshal.GetRawUtf8Value(item).ToArray();
            bytes += utf8.Length;
            rawPayloads[index] = utf8;
            elements[index] = item;
            index++;
        }

        payloads = rawPayloads;
        items = elements;
        totalBytes = bytes;
        error = null;
        return true;
    }
}
