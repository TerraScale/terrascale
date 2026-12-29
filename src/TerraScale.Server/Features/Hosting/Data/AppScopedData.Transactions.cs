using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class AppScopedData
{
    private readonly record struct TxEngineSlot(int OriginalIndex, bool RestoreAsUpsert, bool HadGuestGuard);

    private readonly union OwnedBatchOutcome(Dictionary<(string Collection, string Id), DateTimeOffset>, CollectionNotFound, HostFailure);

    public async ValueTask<AppScopedTransactionOutcome> ExecuteTransactionAsync(
        TransactionOperation[] operations,
        bool returnDocuments,
        bool limited,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawTrace = new TransactionTrace { Limited = limited };
            var rawOutcome = await _engine.ExecuteTransactionAsync(_target.EngineKey, new TransactionRequest(operations, returnDocuments), rawTrace, cancellationToken).ConfigureAwait(false);
            if (rawTrace.Unmet is { } unmet)
            {
                return DbWrites.MapPrecondition(unmet, rawTrace.Operation);
            }

            return await MapUnscopedTransactionAsync(operations, rawTrace.Operation, rawOutcome, cancellationToken).ConfigureAwait(false);
        }

        var schemas = new Dictionary<string, CollectionDefinition>(StringComparer.Ordinal);
        var scopedOps = new TransactionOperation[operations.Length];
        var guestGuards = new DateTimeOffset?[operations.Length];

        for (var i = 0; i < operations.Length; i++)
        {
            var op = operations[i];
            if (!schemas.ContainsKey(op.Collection))
            {
                switch (await ValidateCollectionAsync(op.Collection, scope, cancellationToken).ConfigureAwait(false))
                {
                    case CollectionNotFound missing:
                        return missing;
                    case HostFailure failure:
                        return failure;
                    case CollectionDefinition def:
                        schemas[op.Collection] = def;
                        break;
                }
            }

            if (op.IfUpdatedAt is { } rawGuard)
            {
                if (!TryParseExpectedTimestamp(rawGuard, out var parsedGuard))
                {
                    return HostFailure.Invalid($"Operation {i}: ifUpdatedAt must be the document's ISO-8601 updatedAt value.");
                }

                guestGuards[i] = parsedGuard;
            }

            if (op.Data is { } rawData)
            {
                if (AppRowScoping.ScopeWritePayload(scope, rawData, out var scopedData, out _) is { } payloadError)
                {
                    return HostFailure.Forbidden($"Operation {i}: {payloadError.Message}");
                }

                scopedOps[i] = op with { Data = scopedData };
            }
            else
            {
                scopedOps[i] = op;
            }
        }

        for (var attempt = 0; attempt < MaxAtomicRetries; attempt++)
        {
            var ownedOutcome = await FetchTransactionOwnedAsync(scopedOps, scope, cancellationToken).ConfigureAwait(false);
            if (ownedOutcome is not Dictionary<(string Collection, string Id), DateTimeOffset> ownedBefore)
            {
                return ownedOutcome switch
                {
                    CollectionNotFound missing => missing,
                    HostFailure failure => failure,
                    Dictionary<(string Collection, string Id), DateTimeOffset> => HostFailure.Internal(),
                };
            }

            var engineOps = new List<TransactionOperation>(scopedOps.Length);
            var engineSlots = new List<TxEngineSlot>(scopedOps.Length);
            var synthetic = new TransactionResultItem?[scopedOps.Length];
            var createdInTx = new HashSet<(string Collection, string Id)>();
            var deletedInTx = new HashSet<(string Collection, string Id)>();
            Dictionary<string, HashSet<string>>? refsToVerify = null;

            HostFailure? prepFailure = null;
            for (var i = 0; i < scopedOps.Length; i++)
            {
                var op = scopedOps[i];
                var schema = schemas[op.Collection];
                if (op.Data is { } opData)
                {
                    CollectPayloadRefs(schema, opData, createdInTx, deletedInTx, ref refsToVerify, out var deletedRefConflict);
                    if (deletedRefConflict)
                    {
                        prepFailure = AppRowScoping.SanitizeScopedForeignKey(i);
                        break;
                    }
                }

                switch (op.Op)
                {
                    case TransactionOpKind.Create:
                        engineOps.Add(op);
                        engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: false));
                        if (ResolveCreateId(op) is { Length: > 0 } createId)
                        {
                            var createKey = (op.Collection, createId);
                            createdInTx.Add(createKey);
                            deletedInTx.Remove(createKey);
                        }

                        break;

                    case TransactionOpKind.Update:
                        var updateKey = (op.Collection, op.Id!);
                        if (createdInTx.Contains(updateKey) && !deletedInTx.Contains(updateKey))
                        {
                            if (guestGuards[i] is not null)
                            {
                                prepFailure = DbWrites.MapDocumentNotFound(new DocumentNotFound(op.Collection, op.Id!), i);
                                break;
                            }

                            engineOps.Add(op with { IfUpdatedAt = null });
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: false));
                        }
                        else if (!deletedInTx.Contains(updateKey) && ownedBefore.TryGetValue(updateKey, out var updateVersion))
                        {
                            if (guestGuards[i] is { } wantUpdate && updateVersion != wantUpdate)
                            {
                                prepFailure = DbWrites.MapPrecondition(new PreconditionFailed(op.Collection, op.Id!, updateVersion), i);
                                break;
                            }

                            engineOps.Add(op with { IfUpdatedAt = FormatTimestamp(updateVersion) });
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: guestGuards[i] is not null));
                        }
                        else
                        {
                            prepFailure = DbWrites.MapDocumentNotFound(new DocumentNotFound(op.Collection, op.Id!), i);
                        }

                        break;

                    case TransactionOpKind.Upsert:
                        var upsertKey = (op.Collection, op.Id!);
                        if (createdInTx.Contains(upsertKey) && !deletedInTx.Contains(upsertKey))
                        {
                            if (guestGuards[i] is not null)
                            {
                                prepFailure = DbWrites.MapDocumentNotFound(new DocumentNotFound(op.Collection, op.Id!), i);
                                break;
                            }

                            engineOps.Add(op with { IfUpdatedAt = null });
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: false));
                        }
                        else if (deletedInTx.Contains(upsertKey))
                        {
                            if (guestGuards[i] is not null)
                            {
                                prepFailure = DbWrites.MapDocumentNotFound(new DocumentNotFound(op.Collection, op.Id!), i);
                                break;
                            }

                            engineOps.Add(new TransactionOperation(TransactionOpKind.Create, op.Collection, op.Id, op.Data));
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: true, HadGuestGuard: false));
                            createdInTx.Add(upsertKey);
                            deletedInTx.Remove(upsertKey);
                        }
                        else if (ownedBefore.TryGetValue(upsertKey, out var upsertVersion))
                        {
                            if (guestGuards[i] is { } wantUpsert && upsertVersion != wantUpsert)
                            {
                                prepFailure = DbWrites.MapPrecondition(new PreconditionFailed(op.Collection, op.Id!, upsertVersion), i);
                                break;
                            }

                            engineOps.Add(op with { IfUpdatedAt = FormatTimestamp(upsertVersion) });
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: guestGuards[i] is not null));
                        }
                        else
                        {
                            if (guestGuards[i] is not null)
                            {
                                prepFailure = DbWrites.MapDocumentNotFound(new DocumentNotFound(op.Collection, op.Id!), i);
                                break;
                            }

                            engineOps.Add(new TransactionOperation(TransactionOpKind.Create, op.Collection, op.Id, op.Data));
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: true, HadGuestGuard: false));
                            createdInTx.Add(upsertKey);
                        }

                        break;

                    case TransactionOpKind.Delete:
                        var deleteKey = (op.Collection, op.Id!);
                        if (createdInTx.Contains(deleteKey) && !deletedInTx.Contains(deleteKey))
                        {
                            if (guestGuards[i] is not null)
                            {
                                prepFailure = DbWrites.MapDocumentNotFound(new DocumentNotFound(op.Collection, op.Id!), i);
                                break;
                            }

                            engineOps.Add(op with { IfUpdatedAt = null });
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: false));
                            createdInTx.Remove(deleteKey);
                            deletedInTx.Add(deleteKey);
                        }
                        else if (!deletedInTx.Contains(deleteKey) && ownedBefore.TryGetValue(deleteKey, out var deleteVersion))
                        {
                            if (guestGuards[i] is { } wantDelete && deleteVersion != wantDelete)
                            {
                                prepFailure = DbWrites.MapPrecondition(new PreconditionFailed(op.Collection, op.Id!, deleteVersion), i);
                                break;
                            }

                            engineOps.Add(op with { IfUpdatedAt = FormatTimestamp(deleteVersion) });
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: guestGuards[i] is not null));
                            deletedInTx.Add(deleteKey);
                        }
                        else if (deletedInTx.Contains(deleteKey) && op.IfExists && guestGuards[i] is null)
                        {
                            engineOps.Add(op with { IfUpdatedAt = null });
                            engineSlots.Add(new TxEngineSlot(i, RestoreAsUpsert: false, HadGuestGuard: false));
                        }
                        else if (op.IfExists && guestGuards[i] is null)
                        {
                            synthetic[i] = new TransactionResultItem(TransactionOpKind.Delete, op.Collection, op.Id!, Document: null, Missing: true);
                        }
                        else
                        {
                            prepFailure = DbWrites.MapDocumentNotFound(new DocumentNotFound(op.Collection, op.Id!), i);
                        }

                        break;
                }

                if (prepFailure is not null)
                {
                    return prepFailure;
                }
            }

            if (refsToVerify is not null)
            {
                if (await VerifyRefsOwnedAsync(refsToVerify, scope, operationIndex: null, cancellationToken).ConfigureAwait(false) is { } refFailure)
                {
                    return refFailure;
                }
            }

            if (engineOps.Count == 0)
            {
                var allSynthetic = new TransactionResultItem[scopedOps.Length];
                for (var i = 0; i < scopedOps.Length; i++)
                {
                    allSynthetic[i] = synthetic[i]!;
                }

                return new TransactionResponse(allSynthetic);
            }

            var trace = new TransactionTrace { Limited = limited };
            var outcome = await _engine.ExecuteTransactionAsync(
                _target.EngineKey,
                new TransactionRequest(engineOps, returnDocuments),
                trace,
                cancellationToken).ConfigureAwait(false);

            if (trace.Unmet is { } unmet)
            {
                var slot = trace.Operation is int engineIdx && engineIdx >= 0 && engineIdx < engineSlots.Count
                    ? engineSlots[engineIdx]
                    : new TxEngineSlot(0, RestoreAsUpsert: false, HadGuestGuard: false);
                if (!slot.HadGuestGuard)
                {
                    continue;
                }

                var recheck = await FetchOwnedDocumentAsync(unmet.Collection, unmet.Id, scope, cancellationToken).ConfigureAwait(false);
                return recheck switch
                {
                    StoredDocument stillOwned => DbWrites.MapPrecondition(new PreconditionFailed(unmet.Collection, unmet.Id, stillOwned.UpdatedAt), slot.OriginalIndex),
                    DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing, slot.OriginalIndex),
                    CollectionNotFound missing => missing,
                    HostFailure failure => failure,
                };
            }

            switch (outcome)
            {
                case TransactionResponse response:
                    return AssembleTransactionResponse(scopedOps.Length, response, engineSlots, synthetic);
                case UniqueConstraintFailure:
                    if (trace.Operation is int uIdx
                        && uIdx >= 0
                        && uIdx < engineSlots.Count
                        && engineSlots[uIdx].RestoreAsUpsert)
                    {
                        var failedOp = engineOps[uIdx];
                        if (failedOp.Id is { Length: > 0 } upsertId
                            && await FetchOwnedDocumentAsync(failedOp.Collection, upsertId, scope, cancellationToken).ConfigureAwait(false) is StoredDocument)
                        {
                            continue;
                        }
                    }

                    var uOrig = MapOriginalOpIndex(trace.Operation, engineSlots);
                    return AppRowScoping.SanitizeScopedUnique(uOrig);
                case CollectionNotFound missing:
                    return missing;
                case DocumentNotFound missing:
                    return DbWrites.MapDocumentNotFound(missing, MapOriginalOpIndex(trace.Operation, engineSlots));
                case EngineValidationFailure invalid:
                    return DbWrites.MapValidation(invalid, MapOriginalOpIndex(trace.Operation, engineSlots));
                case ForeignKeyFailure:
                    return AppRowScoping.SanitizeScopedForeignKey(MapOriginalOpIndex(trace.Operation, engineSlots));
                case StorageFailure storage:
                    return DbWrites.MapStorage(storage, MapOriginalOpIndex(trace.Operation, engineSlots));
            }
        }

        return HostFailure.Conflict("The transaction conflicted with a concurrent write; retry.");
    }

    private async ValueTask<OwnedBatchOutcome> FetchTransactionOwnedAsync(
        TransactionOperation[] operations,
        AppRowScope scope,
        CancellationToken cancellationToken)
    {
        Dictionary<string, HashSet<string>>? needed = null;
        HashSet<(string Collection, string Id)>? created = null;

        for (var i = 0; i < operations.Length; i++)
        {
            var op = operations[i];
            if (op.Op == TransactionOpKind.Create)
            {
                if (ResolveCreateId(op) is { Length: > 0 } cid)
                {
                    (created ??= new HashSet<(string, string)>()).Add((op.Collection, cid));
                }

                continue;
            }

            if (op.Id is not { Length: > 0 } id)
            {
                continue;
            }

            if (created is not null && created.Contains((op.Collection, id)))
            {
                continue;
            }

            needed ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (!needed.TryGetValue(op.Collection, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                needed[op.Collection] = set;
            }

            set.Add(id);
        }

        var result = new Dictionary<(string Collection, string Id), DateTimeOffset>();
        if (needed is null)
        {
            return result;
        }

        foreach (var (collection, idSet) in needed)
        {
            var ids = new List<string>(idSet);
            var offset = 0;
            while (offset < ids.Count)
            {
                if (offset == 0 && ids.Count <= 500)
                {
                    var query = new QueryRequest(
                        Where: AppRowScoping.TenantAndIds(scope, ids),
                        Select: [scope.TenantField],
                        Limit: ids.Count,
                        Offset: 0,
                        IncludeTotal: false);
                    var outcome = await _engine.QueryAsync(_target.EngineKey, collection, query, cancellationToken).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case QueryResponse page:
                            for (var j = 0; j < page.Items.Count; j++)
                            {
                                result[(collection, page.Items[j].Id)] = page.Items[j].UpdatedAt;
                            }

                            break;
                        case CollectionNotFound missing:
                            return missing;
                        case EngineValidationFailure invalid:
                            return AppDataAccess.MapValidation(invalid);
                        case StorageFailure storage:
                            return AppDataAccess.MapStorage(storage);
                    }

                    break;
                }

                var chunkSize = Math.Min(500, ids.Count - offset);
                var chunk = ids.GetRange(offset, chunkSize);
                var chunkQuery = new QueryRequest(
                    Where: AppRowScoping.TenantAndIds(scope, chunk),
                    Select: [scope.TenantField],
                    Limit: chunk.Count,
                    Offset: 0,
                    IncludeTotal: false);
                var chunkOutcome = await _engine.QueryAsync(_target.EngineKey, collection, chunkQuery, cancellationToken).ConfigureAwait(false);
                switch (chunkOutcome)
                {
                    case QueryResponse page:
                        for (var j = 0; j < page.Items.Count; j++)
                        {
                            result[(collection, page.Items[j].Id)] = page.Items[j].UpdatedAt;
                        }

                        break;
                    case CollectionNotFound missing:
                        return missing;
                    case EngineValidationFailure invalid:
                        return AppDataAccess.MapValidation(invalid);
                    case StorageFailure storage:
                        return AppDataAccess.MapStorage(storage);
                }

                offset += chunkSize;
            }
        }

        return result;
    }

    private static TransactionResponse AssembleTransactionResponse(
        int totalCount,
        TransactionResponse engineResponse,
        List<TxEngineSlot> engineSlots,
        TransactionResultItem?[] synthetic)
    {
        var assembled = new TransactionResultItem[totalCount];
        for (var i = 0; i < totalCount; i++)
        {
            if (synthetic[i] is { } synth)
            {
                assembled[i] = synth;
            }
        }

        for (var i = 0; i < engineSlots.Count && i < engineResponse.Results.Count; i++)
        {
            var slot = engineSlots[i];
            var item = engineResponse.Results[i];
            assembled[slot.OriginalIndex] = slot.RestoreAsUpsert
                ? item with { Op = TransactionOpKind.Upsert }
                : item;
        }

        return new TransactionResponse(assembled);
    }

    private static int? MapOriginalOpIndex(int? engineIndex, List<TxEngineSlot> slots) =>
        engineIndex is int idx && idx >= 0 && idx < slots.Count
            ? slots[idx].OriginalIndex
            : engineIndex;

    private static string? ResolveCreateId(TransactionOperation op)
    {
        if (op.Id is { Length: > 0 } explicitId)
        {
            return explicitId;
        }

        if (op.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("id", out var idProp)
            && idProp.ValueKind == JsonValueKind.String
            && idProp.GetString() is { Length: > 0 } bodyId)
        {
            return bodyId;
        }

        return null;
    }

    private async ValueTask<AppScopedTransactionOutcome> MapUnscopedTransactionAsync(
        TransactionOperation[] operations,
        int? operationIndex,
        TransactionOutcome outcome,
        CancellationToken cancellationToken) => outcome switch
    {
        TransactionResponse response => response,
        CollectionNotFound missing => missing,
        DocumentNotFound missing => DbWrites.MapDocumentNotFound(missing, operationIndex),
        EngineValidationFailure invalid => DbWrites.MapValidation(invalid, operationIndex),
        UniqueConstraintFailure unique => DbWrites.MapUnique(unique, operationIndex),
        ForeignKeyFailure fk => await MapUnscopedTxForeignKeyAsync(operations, operationIndex, fk, cancellationToken).ConfigureAwait(false),
        StorageFailure storage => DbWrites.MapStorage(storage, operationIndex),
    };

    private ValueTask<HostFailure> MapUnscopedTxForeignKeyAsync(
        TransactionOperation[] operations,
        int? operationIndex,
        ForeignKeyFailure fk,
        CancellationToken cancellationToken)
    {
        string? collection = null;
        string? id = null;
        JsonElement? payload = null;
        var isDelete = false;
        if (operationIndex is int index && index >= 0 && index < operations.Length)
        {
            var failedOp = operations[index];
            collection = failedOp.Collection;
            id = failedOp.Id;
            payload = failedOp.Data;
            isDelete = failedOp.Op == TransactionOpKind.Delete;
        }

        return DbWrites.MapForeignKeyAsync(
            _engine,
            _target.EngineKey,
            collection,
            id,
            payload,
            isDelete,
            fk,
            operationIndex,
            cancellationToken);
    }
}
