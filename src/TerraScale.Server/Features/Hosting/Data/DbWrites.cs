using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class DbWrites(AppDataAccess access, LargeWriteTurns turns, CloudflarePurgeQueue purgeQueue)
{
    private sealed record DeletedPayload(bool Deleted);

    private sealed record BulkInsertPayload(int Count, IReadOnlyList<string> Ids);

    private sealed record BulkCountPayload(int Count);

    public ValueTask<HostCallResult> InsertAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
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

        if (!TryReadObjectProperty(request.Meta, "data", out var data, out var dataError))
        {
            return ValueTask.FromResult<HostCallResult>(dataError!);
        }

        if (!TryReadOptionalDocumentId(request.Meta, "id", out var explicitId, out var idError))
        {
            return ValueTask.FromResult<HostCallResult>(idError!);
        }

        var reserved = false;
        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: true, IsDelete: false, Collection: collection),
            async (ctx, ct) =>
            {
                if (!reserved)
                {
                    if (!ctx.Batch.TryReserve(1))
                    {
                        return AppDataWriteResult.Failed(SingleQuotaFailure(ctx.Batch));
                    }

                    reserved = true;
                }

                var outcome = await ctx.Engine.InsertDocumentAsync(ctx.Target.EngineKey, collection, data, explicitId, ct).ConfigureAwait(false);
                return await MapWriteOutcomeAsync(ctx, collection, explicitId, data, isCreate: true, outcome, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public ValueTask<HostCallResult> UpdateAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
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

        if (!AppDataAccess.TryReadDocumentId(request.Meta, out var id, out var idError))
        {
            return ValueTask.FromResult<HostCallResult>(idError!);
        }

        if (!TryReadObjectProperty(request.Meta, "data", out var data, out var dataError))
        {
            return ValueTask.FromResult<HostCallResult>(dataError!);
        }

        if (!TryReadOptionalBool(request.Meta, "replace", defaultValue: false, out var replace, out var replaceError))
        {
            return ValueTask.FromResult<HostCallResult>(replaceError!);
        }

        if (!TryReadExpectedUpdatedAt(request.Meta, out var expectedUpdatedAt, out var expectedError))
        {
            return ValueTask.FromResult<HostCallResult>(expectedError!);
        }

        var partial = !replace;
        var reserved = false;
        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: true, IsDelete: false, Collection: collection),
            async (ctx, ct) =>
            {
                if (!reserved)
                {
                    if (!ctx.Batch.TryReserve(1))
                    {
                        return AppDataWriteResult.Failed(SingleQuotaFailure(ctx.Batch));
                    }

                    reserved = true;
                }

                if (expectedUpdatedAt is not null)
                {
                    var conditional = await ctx.Engine.UpdateDocumentConditionalAsync(
                        ctx.Target.EngineKey,
                        collection,
                        id,
                        data,
                        partial,
                        expectedUpdatedAt,
                        ct).ConfigureAwait(false);
                    return await MapConditionalWriteOutcomeAsync(ctx, collection, id, data, conditional, ct).ConfigureAwait(false);
                }

                var outcome = await ctx.Engine.UpdateDocumentAsync(
                    ctx.Target.EngineKey,
                    collection,
                    id,
                    data,
                    partial,
                    ct).ConfigureAwait(false);
                return await MapWriteOutcomeAsync(ctx, collection, id, data, isCreate: false, outcome, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public ValueTask<HostCallResult> UpsertAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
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

        if (!AppDataAccess.TryReadDocumentId(request.Meta, out var id, out var idError))
        {
            return ValueTask.FromResult<HostCallResult>(idError!);
        }

        if (!TryReadObjectProperty(request.Meta, "data", out var data, out var dataError))
        {
            return ValueTask.FromResult<HostCallResult>(dataError!);
        }

        if (!TryReadExpectedUpdatedAt(request.Meta, out var expectedUpdatedAt, out var expectedError))
        {
            return ValueTask.FromResult<HostCallResult>(expectedError!);
        }

        var reserved = false;
        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: true, IsDelete: false, Collection: collection),
            async (ctx, ct) =>
            {
                if (!reserved)
                {
                    if (!ctx.Batch.TryReserve(1))
                    {
                        return AppDataWriteResult.Failed(SingleQuotaFailure(ctx.Batch));
                    }

                    reserved = true;
                }

                if (expectedUpdatedAt is not null)
                {
                    var conditional = await ctx.Engine.UpdateDocumentConditionalAsync(
                        ctx.Target.EngineKey,
                        collection,
                        id,
                        data,
                        partial: false,
                        expectedUpdatedAt,
                        ct).ConfigureAwait(false);
                    return await MapConditionalWriteOutcomeAsync(ctx, collection, id, data, conditional, ct).ConfigureAwait(false);
                }

                var outcome = await ctx.Engine.UpsertDocumentAsync(
                    ctx.Target.EngineKey,
                    collection,
                    id,
                    data,
                    ct).ConfigureAwait(false);
                return await MapWriteOutcomeAsync(ctx, collection, id, data, isCreate: false, outcome, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public ValueTask<HostCallResult> DeleteAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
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

        if (!AppDataAccess.TryReadDocumentId(request.Meta, out var id, out var idError))
        {
            return ValueTask.FromResult<HostCallResult>(idError!);
        }

        if (!TryReadExpectedUpdatedAt(request.Meta, out var expectedUpdatedAt, out var expectedError))
        {
            return ValueTask.FromResult<HostCallResult>(expectedError!);
        }

        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Documents, bytesIn, IsBatch: false, IsDelete: true, Collection: collection),
            async (ctx, ct) =>
            {
                if (expectedUpdatedAt is not null)
                {
                    var conditional = await ctx.Engine.DeleteDocumentConditionalAsync(
                        ctx.Target.EngineKey,
                        collection,
                        id,
                        expectedUpdatedAt,
                        ct).ConfigureAwait(false);
                    return await MapConditionalDeleteOutcomeAsync(ctx, collection, id, conditional, ct).ConfigureAwait(false);
                }

                var outcome = await ctx.Engine.DeleteDocumentAsync(
                    ctx.Target.EngineKey,
                    collection,
                    id,
                    ct).ConfigureAwait(false);
                return await MapDeleteOutcomeAsync(ctx, collection, id, outcome, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private ValueTask<AppDataWriteResult> MapWriteOutcomeAsync(
        AppDataWriteContext ctx,
        string collection,
        string? documentId,
        JsonElement payload,
        bool isCreate,
        WriteDocumentOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        StoredDocument doc => ValueTask.FromResult(CompleteSingleDocument(ctx, collection, doc, isCreate, cancellationToken)),
        CollectionNotFound missing => ValueTask.FromResult(AppDataWriteResult.CollectionMissing(missing.Name)),
        DocumentNotFound missing => ValueTask.FromResult(AppDataWriteResult.Failed(MapDocumentNotFound(missing))),
        EngineValidationFailure invalid => ValueTask.FromResult(AppDataWriteResult.Failed(MapValidation(invalid))),
        UniqueConstraintFailure unique => ValueTask.FromResult(AppDataWriteResult.Failed(MapUnique(unique))),
        ForeignKeyFailure fk => MapForeignKeyFailedAsync(ctx.Engine, ctx.Target.EngineKey, collection, documentId, payload, isDelete: false, fk, operationIndex: null, cancellationToken),
        StorageFailure storage => ValueTask.FromResult(AppDataWriteResult.Failed(MapStorage(storage))),
    };

    private ValueTask<AppDataWriteResult> MapConditionalWriteOutcomeAsync(
        AppDataWriteContext ctx,
        string collection,
        string documentId,
        JsonElement payload,
        ConditionalWriteOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        StoredDocument doc => ValueTask.FromResult(CompleteSingleDocument(ctx, collection, doc, isCreate: false, cancellationToken)),
        CollectionNotFound missing => ValueTask.FromResult(AppDataWriteResult.CollectionMissing(missing.Name)),
        DocumentNotFound missing => ValueTask.FromResult(AppDataWriteResult.Failed(MapDocumentNotFound(missing))),
        PreconditionFailed failed => ValueTask.FromResult(AppDataWriteResult.Failed(MapPrecondition(failed))),
        EngineValidationFailure invalid => ValueTask.FromResult(AppDataWriteResult.Failed(MapValidation(invalid))),
        UniqueConstraintFailure unique => ValueTask.FromResult(AppDataWriteResult.Failed(MapUnique(unique))),
        ForeignKeyFailure fk => MapForeignKeyFailedAsync(ctx.Engine, ctx.Target.EngineKey, collection, documentId, payload, isDelete: false, fk, operationIndex: null, cancellationToken),
        StorageFailure storage => ValueTask.FromResult(AppDataWriteResult.Failed(MapStorage(storage))),
    };

    private ValueTask<AppDataWriteResult> MapDeleteOutcomeAsync(
        AppDataWriteContext ctx,
        string collection,
        string documentId,
        DeleteDocumentOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        DocumentDeleted deleted => ValueTask.FromResult(CompleteSingleDelete(ctx, collection, deleted, cancellationToken)),
        CollectionNotFound missing => ValueTask.FromResult(AppDataWriteResult.CollectionMissing(missing.Name)),
        DocumentNotFound missing => ValueTask.FromResult(AppDataWriteResult.Failed(MapDocumentNotFound(missing))),
        ForeignKeyFailure fk => MapForeignKeyFailedAsync(ctx.Engine, ctx.Target.EngineKey, collection, documentId, payload: null, isDelete: true, fk, operationIndex: null, cancellationToken),
        StorageFailure storage => ValueTask.FromResult(AppDataWriteResult.Failed(MapStorage(storage))),
    };

    private ValueTask<AppDataWriteResult> MapConditionalDeleteOutcomeAsync(
        AppDataWriteContext ctx,
        string collection,
        string documentId,
        ConditionalDeleteOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        DocumentDeleted deleted => ValueTask.FromResult(CompleteSingleDelete(ctx, collection, deleted, cancellationToken)),
        CollectionNotFound missing => ValueTask.FromResult(AppDataWriteResult.CollectionMissing(missing.Name)),
        DocumentNotFound missing => ValueTask.FromResult(AppDataWriteResult.Failed(MapDocumentNotFound(missing))),
        PreconditionFailed failed => ValueTask.FromResult(AppDataWriteResult.Failed(MapPrecondition(failed))),
        EngineValidationFailure invalid => ValueTask.FromResult(AppDataWriteResult.Failed(MapValidation(invalid))),
        ForeignKeyFailure fk => MapForeignKeyFailedAsync(ctx.Engine, ctx.Target.EngineKey, collection, documentId, payload: null, isDelete: true, fk, operationIndex: null, cancellationToken),
        StorageFailure storage => ValueTask.FromResult(AppDataWriteResult.Failed(MapStorage(storage))),
    };

    private AppDataWriteResult CompleteSingleDocument(
        AppDataWriteContext ctx,
        string collection,
        StoredDocument doc,
        bool isCreate,
        CancellationToken cancellationToken)
    {
        ctx.Batch.Commit(1);
        var purge = isCreate
            ? AppDataPurgeTarget.Created(collection)
            : AppDataPurgeTarget.Document(collection, doc.Id);
        if (cancellationToken.IsCancellationRequested)
        {
            EnqueuePurgesDirect(purgeQueue, ctx.Target, [purge]);
            return AppDataWriteResult.Failed(HostFailure.Timeout(), operations: 1);
        }

        var result = AppDataAccess.ToJsonElement(doc, out var bytesOut);
        return AppDataWriteResult.Ok(result, rowsWritten: 1, bytesOut: bytesOut, purges: [purge], operations: 1);
    }

    private AppDataWriteResult CompleteSingleDelete(
        AppDataWriteContext ctx,
        string collection,
        DocumentDeleted deleted,
        CancellationToken cancellationToken)
    {
        var purge = AppDataPurgeTarget.Document(collection, deleted.Id);
        if (cancellationToken.IsCancellationRequested)
        {
            EnqueuePurgesDirect(purgeQueue, ctx.Target, [purge]);
            return AppDataWriteResult.Failed(HostFailure.Timeout(), operations: 1);
        }

        var result = AppDataAccess.ToJsonElement(new DeletedPayload(true), out var bytesOut);
        return AppDataWriteResult.Ok(result, rowsWritten: 1, bytesOut: bytesOut, purges: [purge], operations: 1);
    }
}
