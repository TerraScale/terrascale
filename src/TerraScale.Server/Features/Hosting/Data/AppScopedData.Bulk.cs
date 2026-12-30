using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class AppScopedData
{
    public async ValueTask<AppScopedTransactionOutcome> BulkInsertAsync(
        string collection,
        ReadOnlyMemory<byte>[] payloads,
        JsonElement[] items,
        TransactionTrace trace,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = await _engine.InsertBatchUtf8Async(_target.EngineKey, collection, payloads, trace, cancellationToken).ConfigureAwait(false);
            return await MapUnscopedBulkInsertAsync(collection, items, trace, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        var validated = await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false);
        if (validated is not CollectionDefinition schema)
        {
            return validated switch
            {
                CollectionNotFound missing => missing,
                HostFailure failure => failure,
                CollectionDefinition => HostFailure.Internal(),
            };
        }

        var scopedPayloads = new ReadOnlyMemory<byte>[items.Length];
        var scopedItems = new JsonElement[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            if (AppRowScoping.ScopeWritePayload(scope, items[i], out var scopedItem, out var scopedBytes) is { } payloadError)
            {
                return HostFailure.Forbidden($"Operation {i}: {payloadError.Message}");
            }

            scopedItems[i] = scopedItem;
            scopedPayloads[i] = scopedBytes;
        }

        if (await ValidateBatchRefsAsync(schema, scopedItems, scope, cancellationToken).ConfigureAwait(false) is { } refFailure)
        {
            return refFailure;
        }

        var outcome = await _engine.InsertBatchUtf8Async(_target.EngineKey, collection, scopedPayloads, trace, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            TransactionResponse response => response,
            CollectionNotFound missing => missing,
            DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing, trace.Operation),
            EngineValidationFailure invalid => DbWrites.MapValidation(invalid, trace.Operation),
            UniqueConstraintFailure => AppRowScoping.SanitizeScopedUnique(trace.Operation),
            ForeignKeyFailure => AppRowScoping.SanitizeScopedForeignKey(trace.Operation),
            StorageFailure storage => DbWrites.MapStorage(storage, trace.Operation),
        };
    }

    public async ValueTask<AppScopedBulkOutcome> BulkUpdateAsync(
        string collection,
        FilterNode where,
        JsonElement data,
        Func<int, bool> tryReserve,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = await _engine.UpdateManyAsync(_target.EngineKey, collection, new BulkUpdateRequest(where, data), tryReserve, cancellationToken).ConfigureAwait(false);
            return await MapUnscopedBulkAsync(collection, data, isDelete: false, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        var scopedFilter = AppRowScoping.ScopeFilter(scope, where);
        if (scopedFilter is not AppScopedFilter ok)
        {
            return scopedFilter switch
            {
                HostFailure filterFailure => filterFailure,
                AppScopedFilter => HostFailure.Internal(),
            };
        }

        var scopedWhere = ok.Where!;
        if (AppRowScoping.ScopeWritePayload(scope, data, out var scopedData, out _) is { } payloadError)
        {
            return payloadError;
        }

        var validated = await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false);
        if (validated is not CollectionDefinition schema)
        {
            return validated switch
            {
                CollectionNotFound missing => missing,
                HostFailure failure => failure,
                CollectionDefinition => HostFailure.Internal(),
            };
        }

        if (await ValidateSinglePayloadRefsAsync(schema, scopedData, scope, operationIndex: null, cancellationToken).ConfigureAwait(false) is { } refFailure)
        {
            return refFailure;
        }

        var outcome = await _engine.UpdateManyAsync(_target.EngineKey, collection, new BulkUpdateRequest(scopedWhere, scopedData), tryReserve, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            BulkWriteResponse response => response,
            BulkWriteLimitExceeded exceeded => exceeded,
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
            UniqueConstraintFailure => AppRowScoping.SanitizeScopedUnique(),
            ForeignKeyFailure => AppRowScoping.SanitizeScopedForeignKey(),
            StorageFailure storage => DbWrites.MapStorage(storage),
        };
    }

    public async ValueTask<AppScopedBulkOutcome> BulkDeleteAsync(
        string collection,
        FilterNode where,
        Func<int, bool> tryReserve,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = await _engine.DeleteManyAsync(_target.EngineKey, collection, new BulkDeleteRequest(where), tryReserve, cancellationToken).ConfigureAwait(false);
            return await MapUnscopedBulkAsync(collection, payload: null, isDelete: true, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        var scopedFilter = AppRowScoping.ScopeFilter(scope, where);
        if (scopedFilter is not AppScopedFilter ok)
        {
            return scopedFilter switch
            {
                HostFailure filterFailure => filterFailure,
                AppScopedFilter => HostFailure.Internal(),
            };
        }

        var scopedWhere = ok.Where!;
        switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
        {
            case CollectionNotFound missing:
                return missing;
            case HostFailure failure:
                return failure;
            case CollectionDefinition:
                break;
        }

        var outcome = await _engine.DeleteManyAsync(_target.EngineKey, collection, new BulkDeleteRequest(scopedWhere), tryReserve, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            BulkWriteResponse response => response,
            BulkWriteLimitExceeded exceeded => exceeded,
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
            UniqueConstraintFailure => AppRowScoping.SanitizeScopedUnique(),
            ForeignKeyFailure => AppRowScoping.SanitizeScopedForeignKey(),
            StorageFailure storage => DbWrites.MapStorage(storage),
        };
    }

    private async ValueTask<HostFailure?> ValidateSinglePayloadRefsAsync(
        CollectionDefinition schema,
        JsonElement payload,
        AppRowScope scope,
        int? operationIndex,
        CancellationToken cancellationToken)
    {
        Dictionary<string, HashSet<string>>? needed = null;
        CollectPayloadRefs(schema, payload, createdInTx: null, deletedInTx: null, ref needed, out var deletedRefConflict);
        if (deletedRefConflict)
        {
            return AppRowScoping.SanitizeScopedForeignKey(operationIndex);
        }

        return needed is null
            ? null
            : await VerifyRefsOwnedAsync(needed, scope, operationIndex, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<HostFailure?> ValidateBatchRefsAsync(
        CollectionDefinition schema,
        JsonElement[] payloads,
        AppRowScope scope,
        CancellationToken cancellationToken)
    {
        Dictionary<string, HashSet<string>>? needed = null;
        for (var i = 0; i < payloads.Length; i++)
        {
            CollectPayloadRefs(schema, payloads[i], createdInTx: null, deletedInTx: null, ref needed, out _);
        }

        return needed is null
            ? null
            : await VerifyRefsOwnedAsync(needed, scope, operationIndex: null, cancellationToken).ConfigureAwait(false);
    }

    private static void CollectPayloadRefs(
        CollectionDefinition schema,
        JsonElement payload,
        HashSet<(string Collection, string Id)>? createdInTx,
        HashSet<(string Collection, string Id)>? deletedInTx,
        ref Dictionary<string, HashSet<string>>? needed,
        out bool deletedRefConflict)
    {
        deletedRefConflict = false;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field.Type != FieldType.Ref || string.IsNullOrEmpty(field.RefCollection))
            {
                continue;
            }

            if (!payload.TryGetProperty(field.Name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (prop.ValueKind != JsonValueKind.String || prop.GetString() is not { Length: > 0 } refId)
            {
                continue;
            }

            var refKey = (field.RefCollection, refId);
            if (deletedInTx is not null && deletedInTx.Contains(refKey) && (createdInTx is null || !createdInTx.Contains(refKey)))
            {
                deletedRefConflict = true;
                return;
            }

            if (createdInTx is not null && createdInTx.Contains(refKey))
            {
                continue;
            }

            needed ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (!needed.TryGetValue(field.RefCollection, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                needed[field.RefCollection] = set;
            }

            set.Add(refId);
        }
    }

    private async ValueTask<HostFailure?> VerifyRefsOwnedAsync(
        Dictionary<string, HashSet<string>> needed,
        AppRowScope scope,
        int? operationIndex,
        CancellationToken cancellationToken)
    {
        foreach (var (refCollection, refIds) in needed)
        {
            switch (await ValidateCollectionAsync(refCollection, scope, cancellationToken).ConfigureAwait(false))
            {
                case CollectionNotFound:
                    return AppRowScoping.SanitizeScopedForeignKey(operationIndex);
                case HostFailure failure:
                    return failure;
                case CollectionDefinition:
                    break;
            }

            var idList = new List<string>(refIds);
            var offset = 0;
            while (offset < idList.Count)
            {
                var chunkSize = Math.Min(500, idList.Count - offset);
                var chunk = chunkSize == idList.Count && offset == 0
                    ? idList
                    : idList.GetRange(offset, chunkSize);
                var query = new QueryRequest(
                    Where: AppRowScoping.TenantAndIds(scope, chunk),
                    Select: [scope.TenantField],
                    Limit: chunk.Count,
                    Offset: 0,
                    IncludeTotal: false);
                var outcome = await _engine.QueryAsync(_target.EngineKey, refCollection, query, cancellationToken).ConfigureAwait(false);
                switch (outcome)
                {
                    case QueryResponse page when page.Items.Count < chunk.Count:
                        return AppRowScoping.SanitizeScopedForeignKey(operationIndex);
                    case QueryResponse:
                        break;
                    case CollectionNotFound:
                        return AppRowScoping.SanitizeScopedForeignKey(operationIndex);
                    case EngineValidationFailure invalid:
                        return AppDataAccess.MapValidation(invalid);
                    case StorageFailure storage:
                        return AppDataAccess.MapStorage(storage);
                }

                offset += chunkSize;
            }
        }

        return null;
    }

    private async ValueTask<AppScopedTransactionOutcome> MapUnscopedBulkInsertAsync(
        string collection,
        JsonElement[] items,
        TransactionTrace trace,
        TransactionOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        TransactionResponse response => response,
        CollectionNotFound missing => missing,
        DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing, trace.Operation),
        EngineValidationFailure invalid => DbWrites.MapValidation(invalid, trace.Operation),
        UniqueConstraintFailure unique => DbWrites.MapUnique(unique, trace.Operation),
        ForeignKeyFailure fk => await DbWrites.MapForeignKeyAsync(
            _engine,
            _target.EngineKey,
            collection,
            documentId: null,
            payload: trace.Operation is int index && index >= 0 && index < items.Length ? items[index] : null,
            isDelete: false,
            fk,
            trace.Operation,
            cancellationToken).ConfigureAwait(false),
        StorageFailure storage => DbWrites.MapStorage(storage, trace.Operation),
    };

    private async ValueTask<AppScopedBulkOutcome> MapUnscopedBulkAsync(
        string collection,
        JsonElement? payload,
        bool isDelete,
        BulkWriteOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        BulkWriteResponse response => response,
        BulkWriteLimitExceeded exceeded => exceeded,
        CollectionNotFound missing => missing,
        EngineValidationFailure invalid => DbWrites.MapValidation(invalid),
        UniqueConstraintFailure unique => DbWrites.MapUnique(unique),
        ForeignKeyFailure fk => await DbWrites.MapForeignKeyAsync(_engine, _target.EngineKey, collection, documentId: null, payload, isDelete, fk, operationIndex: null, cancellationToken).ConfigureAwait(false),
        StorageFailure storage => DbWrites.MapStorage(storage),
    };
}
