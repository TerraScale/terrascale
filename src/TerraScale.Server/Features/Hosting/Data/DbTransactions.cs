using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed class DbTransactions(AppDataAccess access, LargeWriteTurns turns, CloudflarePurgeQueue purgeQueue)
{
    public ValueTask<HostCallResult> ExecuteAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (DbWrites.CheckPayloadSize(request, LargeWrites.MaxBodyBytes, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!DbWrites.TryReadOptionalBool(request.Meta, "returnDocuments", defaultValue: true, out var returnDocuments, out var returnError))
        {
            return ValueTask.FromResult<HostCallResult>(returnError!);
        }

        if (!TryParseOperations(request.Meta, out var operations, out var parseError))
        {
            return ValueTask.FromResult<HostCallResult>(parseError!);
        }

        var txRequest = new TransactionRequest(operations!, returnDocuments);
        var reserved = false;
        return access.ExecuteWriteAsync(
            invocation,
            new AppDataWriteOptions(bindingName, EndpointGroups.Transactions, bytesIn, IsBatch: true, IsDelete: false),
            async (ctx, ct) =>
            {
                if (!reserved)
                {
                    if (!ctx.Batch.TryReserve(operations!.Length))
                    {
                        return AppDataWriteResult.Failed(ctx.Batch.ExceededFailure());
                    }

                    reserved = true;
                }

                var turnOutcome = await turns.EnterAsync(ctx.Target.Database.ProjectId, operations!.Length, ct).ConfigureAwait(false);
                return turnOutcome switch
                {
                    LargeWriteBusy busy => AppDataWriteResult.Failed(DbWrites.MapLargeWriteBusy(busy, ct)),
                    LargeWriteTurn turn => await ExecuteInTurnAsync(ctx, turn, txRequest, operations, bytesIn, ct).ConfigureAwait(false),
                };
            },
            cancellationToken);
    }

    private async ValueTask<AppDataWriteResult> ExecuteInTurnAsync(
        AppDataWriteContext ctx,
        LargeWriteTurn turn,
        TransactionRequest request,
        TransactionOperation[] operations,
        long bytesIn,
        CancellationToken cancellationToken)
    {
        using (turn)
        {
            var trace = new TransactionTrace
            {
                Limited = operations.Length > DocumentEngine.InternalBatchOperations || bytesIn > RequestBodyLimits.GlobalBytes,
            };
            var outcome = await ctx.Engine.ExecuteTransactionAsync(ctx.Target.EngineKey, request, trace, cancellationToken).ConfigureAwait(false);
            if (trace.Unmet is { } unmet)
            {
                return AppDataWriteResult.Failed(DbWrites.MapPrecondition(unmet, trace.Operation));
            }

            return outcome switch
            {
                TransactionResponse response => CompleteTransaction(ctx, response, request.ReturnDocuments, cancellationToken),
                CollectionNotFound missing => AppDataWriteResult.CollectionMissing(missing.Name),
                DocumentNotFound missing => AppDataWriteResult.Failed(DbWrites.MapDocumentNotFound(missing, trace.Operation)),
                EngineValidationFailure invalid => AppDataWriteResult.Failed(DbWrites.MapValidation(invalid, trace.Operation)),
                UniqueConstraintFailure unique => AppDataWriteResult.Failed(DbWrites.MapUnique(unique, trace.Operation)),
                ForeignKeyFailure fk => await MapTransactionForeignKeyAsync(ctx, operations, trace.Operation, fk, cancellationToken).ConfigureAwait(false),
                StorageFailure storage => AppDataWriteResult.Failed(DbWrites.MapStorage(storage, trace.Operation)),
            };
        }
    }

    private AppDataWriteResult CompleteTransaction(
        AppDataWriteContext ctx,
        TransactionResponse response,
        bool returnDocuments,
        CancellationToken cancellationToken)
    {
        var count = response.Results.Count;
        ctx.Batch.Commit(count);
        var purges = BuildPurges(response.Results);
        if (cancellationToken.IsCancellationRequested)
        {
            if (purges is not null)
            {
                DbWrites.EnqueuePurgesDirect(purgeQueue, ctx.Target, purges);
            }

            return AppDataWriteResult.Failed(HostFailure.Timeout(), operations: count);
        }

        var finalResponse = returnDocuments
            ? response
            : StripDocuments(response.Results);
        var result = AppDataAccess.ToJsonElement(finalResponse, out var bytesOut);
        return AppDataWriteResult.Ok(result, rowsWritten: count, bytesOut: bytesOut, purges: purges, operations: count);
    }

    private static ValueTask<AppDataWriteResult> MapTransactionForeignKeyAsync(
        AppDataWriteContext ctx,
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

        return DbWrites.MapForeignKeyFailedAsync(
            ctx.Engine,
            ctx.Target.EngineKey,
            collection,
            id,
            payload,
            isDelete,
            fk,
            operationIndex,
            cancellationToken);
    }

    private static List<AppDataPurgeTarget>? BuildPurges(IReadOnlyList<TransactionResultItem> results)
    {
        List<AppDataPurgeTarget>? purges = null;
        for (var i = 0; i < results.Count; i++)
        {
            var item = results[i];
            if (!item.Missing && item.Collection.Length > 0)
            {
                (purges ??= new List<AppDataPurgeTarget>(results.Count)).Add(AppDataPurgeTarget.Document(item.Collection, item.Id));
            }
        }

        return purges;
    }

    private static TransactionResponse StripDocuments(IReadOnlyList<TransactionResultItem> results)
    {
        var stripped = new TransactionResultItem[results.Count];
        for (var i = 0; i < results.Count; i++)
        {
            var item = results[i];
            stripped[i] = item with { Document = null, UpdatedAt = item.Document?.UpdatedAt };
        }

        return new TransactionResponse(stripped);
    }

    private static bool TryParseOperations(JsonElement meta, out TransactionOperation[]? operations, out HostFailure? error)
    {
        operations = null;
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("operations", out var prop)
            || prop.ValueKind != JsonValueKind.Array)
        {
            error = HostFailure.Invalid("operations must be an array of transaction operations.");
            return false;
        }

        var count = prop.GetArrayLength();
        if (count == 0)
        {
            error = HostFailure.Invalid("Transaction must contain at least 1 operation.");
            return false;
        }

        if (count > DocumentEngine.MaxTransactionOperations)
        {
            error = HostFailure.Limit($"Transaction cannot contain more than {DocumentEngine.MaxTransactionOperations} operations.");
            return false;
        }

        var parsed = new TransactionOperation[count];
        var index = 0;
        foreach (var item in prop.EnumerateArray())
        {
            if (!TryParseOperation(item, index, out var operation, out error))
            {
                return false;
            }

            parsed[index++] = operation!;
        }

        operations = parsed;
        error = null;
        return true;
    }

    private static bool TryParseOperation(JsonElement item, int index, out TransactionOperation? operation, out HostFailure? error)
    {
        operation = null;
        if (item.ValueKind != JsonValueKind.Object)
        {
            error = HostFailure.Invalid($"Operation {index} must be a JSON object.");
            return false;
        }

        if (item.TryGetProperty("database", out var dbProp) && dbProp.ValueKind != JsonValueKind.Null)
        {
            error = HostFailure.Invalid($"Operation {index} cannot specify 'database'; a transaction stays inside one database.");
            return false;
        }

        if (!TryReadOpKind(item, index, out var opKind, out error))
        {
            return false;
        }

        if (!item.TryGetProperty("collection", out var colProp)
            || colProp.ValueKind != JsonValueKind.String
            || colProp.GetString() is not { Length: > 0 } collection
            || !Identifiers.IsValidName(collection))
        {
            error = HostFailure.Invalid($"Operation {index} requires a valid collection name.");
            return false;
        }

        string? id = null;
        if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null)
        {
            if (idProp.ValueKind != JsonValueKind.String
                || idProp.GetString() is not { Length: > 0 } idValue
                || !Identifiers.IsValidDocumentId(idValue))
            {
                error = HostFailure.Invalid($"Operation {index} has an invalid document id.");
                return false;
            }

            id = idValue;
        }

        if (opKind != TransactionOpKind.Create && id is null)
        {
            error = HostFailure.Invalid($"Operation {index} requires a valid document id.");
            return false;
        }

        JsonElement? data = null;
        if (item.TryGetProperty("data", out var dataProp) && dataProp.ValueKind != JsonValueKind.Null)
        {
            if (dataProp.ValueKind != JsonValueKind.Object)
            {
                error = HostFailure.Invalid($"Operation {index} data must be a JSON object.");
                return false;
            }

            data = dataProp;
        }

        if (opKind != TransactionOpKind.Delete && data is null)
        {
            error = HostFailure.Invalid($"Operation {index} requires a data object.");
            return false;
        }

        if (opKind == TransactionOpKind.Delete && data is not null)
        {
            error = HostFailure.Invalid($"Operation {index} (delete) does not accept data.");
            return false;
        }

        if (!DbWrites.TryReadOptionalBool(item, "ifExists", defaultValue: false, out var ifExists, out var ifExistsError))
        {
            error = HostFailure.Invalid($"Operation {index}: {ifExistsError!.Message}");
            return false;
        }

        if (ifExists && opKind != TransactionOpKind.Delete)
        {
            error = HostFailure.Invalid($"Operation {index}: only delete accepts ifExists.");
            return false;
        }

        if (!TryReadOperationExpectedUpdatedAt(item, index, opKind, out var expectedUpdatedAt, out error))
        {
            return false;
        }

        operation = new TransactionOperation(opKind, collection, id, data, ifExists, expectedUpdatedAt);
        error = null;
        return true;
    }

    private static bool TryReadOpKind(JsonElement item, int index, out TransactionOpKind kind, out HostFailure? error)
    {
        if (!item.TryGetProperty("op", out var prop) || prop.ValueKind != JsonValueKind.String || prop.GetString() is not { Length: > 0 } text)
        {
            kind = default;
            error = HostFailure.Invalid($"Operation {index} requires an op (insert, update, upsert, or delete).");
            return false;
        }

        if (string.Equals(text, "insert", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, "create", StringComparison.OrdinalIgnoreCase))
        {
            kind = TransactionOpKind.Create;
            error = null;
            return true;
        }

        if (string.Equals(text, "update", StringComparison.OrdinalIgnoreCase))
        {
            kind = TransactionOpKind.Update;
            error = null;
            return true;
        }

        if (string.Equals(text, "upsert", StringComparison.OrdinalIgnoreCase))
        {
            kind = TransactionOpKind.Upsert;
            error = null;
            return true;
        }

        if (string.Equals(text, "delete", StringComparison.OrdinalIgnoreCase))
        {
            kind = TransactionOpKind.Delete;
            error = null;
            return true;
        }

        kind = default;
        error = HostFailure.Invalid($"Operation {index} has unsupported op '{text}'; expected insert, update, upsert, or delete.");
        return false;
    }

    private static bool TryReadOperationExpectedUpdatedAt(
        JsonElement item,
        int index,
        TransactionOpKind kind,
        out string? expectedUpdatedAt,
        out HostFailure? error)
    {
        var hasExpected = item.TryGetProperty("expectedUpdatedAt", out var expectedProp) && expectedProp.ValueKind != JsonValueKind.Null;
        var hasIfUpdated = item.TryGetProperty("ifUpdatedAt", out var ifUpdatedProp) && ifUpdatedProp.ValueKind != JsonValueKind.Null;
        if (hasExpected && hasIfUpdated)
        {
            expectedUpdatedAt = null;
            error = HostFailure.Invalid($"Operation {index} must specify only one of expectedUpdatedAt or ifUpdatedAt.");
            return false;
        }

        if (!hasExpected && !hasIfUpdated)
        {
            expectedUpdatedAt = null;
            error = null;
            return true;
        }

        if (kind == TransactionOpKind.Create)
        {
            expectedUpdatedAt = null;
            error = HostFailure.Invalid($"Operation {index} (insert) does not accept expectedUpdatedAt.");
            return false;
        }

        var chosen = hasExpected ? expectedProp : ifUpdatedProp;
        if (chosen.ValueKind != JsonValueKind.String || chosen.GetString() is not { Length: > 0 } value || string.IsNullOrWhiteSpace(value))
        {
            expectedUpdatedAt = null;
            error = HostFailure.Invalid($"Operation {index} expectedUpdatedAt must be a non-empty ISO-8601 timestamp string.");
            return false;
        }

        expectedUpdatedAt = value;
        error = null;
        return true;
    }
}
