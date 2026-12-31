using System.Globalization;
using System.Text.Json;
using TerraScale.Server.Features.Queues;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class TransactionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue, DatabaseCatchUp catchUp, RequestAuth auth, TransactionTickets tickets, LargeWriteTurns turns, QueueService queues, QueueAuthority authority, FleetKeyAccess fleet) : Endpoint<TransactionRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/transactions");
        Alias("/databases/{database}/transactions");
        AuthenticateInHandler();
        Tags("Transactions");
        Summary("Run transaction");
        Description($"Atomically applies up to {DocumentEngine.MaxTransactionOperations} Create, Update, Upsert, Delete, Enqueue, Publish, Ack and Check operations across collections, with a body of up to 32 MiB; all succeed or none do. Enqueue and Publish take a queue or topic name in collection and a send request, including an optional tenant label, in data. Ack takes a queue name in collection, a message id in id and {{ lease }} in data; a lease that is no longer valid fails the whole transaction with 409 lease_lost and writes nothing. A Delete with ifExists accepts a document that is not there. With returnDocuments: false the response holds the updatedAt of each written document instead of the document. With ifUpdatedAt on an Update, Upsert or Delete, the transaction is refused with 412 when that document has another version. Check takes a collection, an id and ifUpdatedAt and does only that: it refuses the transaction with 412 when the document has another version and with 404 when it is gone, and never writes the document, so its updatedAt stays. An error names the operation that failed. Above 250 operations or a body of 2 MiB, more than 5 s of writer time rolls everything back with 422 transaction_timeout, which must not be retried unchanged. Transactions of more than 1,000 operations take a turn per processor core first; when none comes within 10 s the answer is 429 large_write_busy with Retry-After and nothing is written. Each committed transaction item counts as one database operation. A rollback counts as zero. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<TransactionResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(TransactionRequest request, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db when request.Prepare is not null || request.CommitTicket.HasValue => await RecoverableAsync(db, request, cancellationToken),
            AuthorizedDatabase db => await ExecuteAsync(db, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> RecoverableAsync(AuthorizedDatabase db, TransactionRequest request, CancellationToken cancellationToken)
    {
        if (request.Operations is not { Count: 0 } || await auth.ResolveCallerAsync(HttpContext, cancellationToken) is not AuthenticatedApiKey key)
        {
            return RequestAuth.ErrorResult(400, "validation_error", "Transaction tickets require an API key and empty operations.");
        }

        if (LargeWrites.HasLargeBody(HttpContext))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", $"The request body is {HttpContext.Request.ContentLength?.ToString(CultureInfo.InvariantCulture) ?? $"more than {RequestBodyLimits.GlobalBytes}"} bytes; this endpoint accepts at most {RequestBodyLimits.GlobalBytes} bytes.");
        }

        if (request.Prepare is { } operations)
        {
            if (request.CommitTicket.HasValue || operations.Count is 0 or > DocumentEngine.InternalBatchOperations
                || operations.Any(static op => op is not { Op: TransactionOpKind.Upsert, Id: not null, Data: not null, IfExists: false }))
            {
                return RequestAuth.ErrorResult(400, "validation_error", "Only upserts with explicit ids can be prepared.");
            }

            var prepared = new TransactionRequest(operations, request.ReturnDocuments);
            if (PlatformGuards.CheckTransaction(db, prepared) is { } blocked)
            {
                return blocked;
            }

            return await engine.CaptureTransactionVersionsAsync(db.EngineKey, prepared, cancellationToken) switch
            {
                TransactionVersions versions => tickets.Prepare(db, key, prepared, versions),
                StorageFailure failure => RequestAuth.MapEngineError(failure),
            };
        }

        return await tickets.CommitAsync(db, key, request.CommitTicket.GetValueOrDefault(),
            (prepared, versions) => ExecuteAsync(db, prepared, cancellationToken, versions), cancellationToken);
    }

    private async ValueTask<IResult> ExecuteAsync(AuthorizedDatabase db, TransactionRequest request, CancellationToken cancellationToken, TransactionVersions? versions = null)
    {
        if (PlatformGuards.CheckTransaction(db, request) is { } blocked)
        {
            return blocked;
        }

        for (var i = 0; i < (request.Operations?.Count ?? 0); i++)
        {
            if (request.Operations![i] is { IfExists: true, Op: not TransactionOpKind.Delete } misplaced)
            {
                return new ApiErrorResult(StatusCodes.Status400BadRequest, "validation_error", "Only Delete accepts ifExists.", new ApiErrorOperation(i, misplaced.Collection, misplaced.Id));
            }
        }

        var hasQueueOp = request.Operations?.Any(static op => op?.Op is TransactionOpKind.Enqueue or TransactionOpKind.Ack or TransactionOpKind.Publish) == true;
        if (hasQueueOp
            && await authority.ForwardAsync(HttpContext, db.Database, request, cancellationToken) is { } forwarded)
        {
            return forwarded;
        }

        if (hasQueueOp && request.Operations is { } operations)
        {
            TransactionOperation[]? labeled = null;
            for (var i = 0; i < operations.Count; i++)
            {
                if (operations[i] is not { Op: TransactionOpKind.Enqueue or TransactionOpKind.Publish, Data: { ValueKind: JsonValueKind.Object } data } op
                    || !data.TryGetProperty("tenant", out var label) || label.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }
                if (label.ValueKind != JsonValueKind.String)
                {
                    return new ApiErrorResult(400, "validation_error", "A tenant label must be a string.", new ApiErrorOperation(i, op.Collection, op.Id));
                }
                var tenant = label.GetString();
                if (QueueEndpointSupport.CheckLabel(db, tenant, fleet) is { } denied) { return denied; }
                (labeled ??= operations.ToArray())[i] = op with { QueueTenant = tenant };
            }
            if (labeled is not null)
            {
                if (await QueueEndpointSupport.CheckLabelsAsync(HttpContext, db, fleet) is { } denied) { return denied; }
                request = request with { Operations = labeled };
            }
        }

        using var scope = hasQueueOp ? authority.EnterScope(db.Database.ProjectId, db.Database.Id) : default;
        using var batch = new BatchReservation(HttpContext);
        if (request.Operations is { Count: > 0 and <= DocumentEngine.MaxTransactionOperations } items && !batch.TryReserve(items.Count))
        {
            return BatchReservation.Exceeded();
        }

        return await LargeWrites.InTurnAsync(await turns.EnterAsync(db.Project.Id, request.Operations?.Count ?? 0, cancellationToken), () => InTurnAsync(db, request, versions, batch, hasQueueOp, cancellationToken));
    }

    private async ValueTask<IResult> InTurnAsync(AuthorizedDatabase db, TransactionRequest request, TransactionVersions? versions, BatchReservation batch, bool hasQueueOp, CancellationToken cancellationToken)
    {
        using var queueOp = hasQueueOp ? authority.EnterOperation() : new QueueOpHandle(null, string.Empty, 0, 0, Allowed: true);
        if (hasQueueOp && !queueOp.Allowed)
        {
            return db.Database.IsStrong ? StrongAuthority.Unavailable(HttpContext) : authority.UnavailableWithRetry(HttpContext, db.Database);
        }

        var (res, trace, refused) = await RunAsync(db.EngineKey, request, versions, cancellationToken);
        if (refused is { } undecided)
        {
            return DatabaseCatchUp.Refusal(HttpContext, undecided);
        }

        if (trace.VersionConflict)
        {
            return RequestAuth.ErrorResult(409, "transaction_conflict", "A prepared document changed before commit.");
        }

        if (trace.Unmet is { } unmet)
        {
            return At(Preconditions.Failed(unmet), request, trace);
        }

        if (trace.QueueError is { } queueError)
        {
            return At(QueueEndpointSupport.Failure(queueError), request, trace);
        }

        if (hasQueueOp && res is StorageFailure sf && string.Equals(sf.Detail, DocumentEngine.QueueOwnerUnavailableDetail, StringComparison.Ordinal))
        {
            return db.Database.IsStrong ? StrongAuthority.Unavailable(HttpContext) : authority.UnavailableWithRetry(HttpContext, db.Database);
        }

        return res switch
        {
            TransactionResponse resp => Committed(db, resp, request.ReturnDocuments, batch, versions is not null, trace),
            CollectionNotFound nf => At(RequestAuth.MapEngineError(nf), request, trace),
            DocumentNotFound dnf => At(RequestAuth.MapEngineError(dnf), request, trace),
            EngineValidationFailure v => At(RequestAuth.MapEngineError(v), request, trace),
            UniqueConstraintFailure u => At(RequestAuth.MapEngineError(u), request, trace),
            ForeignKeyFailure fk => At(RequestAuth.MapEngineError(fk), request, trace),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private async ValueTask<(TransactionOutcome Outcome, TransactionTrace Trace, PeersUndecided? Refused)> RunAsync(string databaseKey, TransactionRequest request, TransactionVersions? versions, CancellationToken cancellationToken)
    {
        var trace = new TransactionTrace { ExpectedVersions = versions, Limited = LargeWrites.IsLimited(HttpContext, request.Operations?.Count ?? 0) };
        var outcome = await engine.ExecuteTransactionAsync(databaseKey, request, trace, cancellationToken);
        HashSet<string>? sought = null;
        while (outcome is CollectionNotFound missing && (sought ??= new HashSet<string>(StringComparer.Ordinal)).Add(missing.Name))
        {
            switch (await catchUp.FindCollectionAsync(databaseKey, missing.Name, cancellationToken))
            {
                case PeersUndecided undecided:
                    return (outcome, trace, undecided);
                case true:
                    trace = new TransactionTrace { ExpectedVersions = versions, Limited = LargeWrites.IsLimited(HttpContext, request.Operations?.Count ?? 0) };
                    outcome = await engine.ExecuteTransactionAsync(databaseKey, request, trace, cancellationToken);
                    break;
                case false:
                    break;
            }
        }

        return (outcome, trace, null);
    }

    private static IResult At(IResult error, TransactionRequest request, TransactionTrace trace) =>
        error is ApiErrorResult result && trace.Operation is { } index && request.Operations[index] is { } failed
            ? result.At(new ApiErrorOperation(index, failed.Collection, failed.Id))
            : error;

    private IResult Committed(AuthorizedDatabase db, TransactionResponse resp, bool returnDocuments, BatchReservation batch, bool recoverable, TransactionTrace trace)
    {
        batch.Commit(resp.Results.Count);
        if (trace.Enqueues is { Count: > 0 } enqueues)
        {
            queues.RecordTransactionEnqueues(db.EngineKey, enqueues);
            HashSet<string> notified = new(StringComparer.Ordinal);
            foreach (var (queue, _) in enqueues)
            {
                if (notified.Add(queue)) { queues.Notify(db.EngineKey, queue); }
            }
        }
        if (trace.Acks is { Count: > 0 } acks)
        {
            queues.RecordTransactionAcks(db.EngineKey, acks);
        }
        foreach (var item in resp.Results)
        {
            if (item.Op is TransactionOpKind.Enqueue or TransactionOpKind.Publish) { continue; }
            if (item.Op == TransactionOpKind.Ack)
            {
                queues.Notify(db.EngineKey, item.Collection);
            }
            else if (item is { Missing: false, Op: not TransactionOpKind.Check, Collection.Length: > 0 })
            {
                purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, item.Collection, item.Id);
            }
        }

        var response = returnDocuments ? resp : new TransactionResponse([.. resp.Results.Select(static item => item with { Document = null, UpdatedAt = item.Document?.UpdatedAt })]);
        return recoverable ? TransactionTickets.Response(response) : DirectJson.Transaction(response);
    }
}
