using TerraScale.Server.Features.Queues;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class TransactionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue, QueueService queues, QueueAuthority authority) : Endpoint<TransactionRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/transactions");
        Alias("/databases/{database}/transactions");
        AuthenticateInHandler();
        Tags("Transactions");
        Summary("Run transaction");
        Description("Atomically applies up to 250 Create, Update, Upsert, Delete and Enqueue operations. Enqueue takes a queue name in collection and a send request in data. All operations commit or roll back together. Each committed transaction item counts as one database operation. A rollback counts as zero. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<TransactionResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(TransactionRequest request, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await ExecuteAsync(db, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ExecuteAsync(AuthorizedDatabase db, TransactionRequest request, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckTransaction(db, request) is { } blocked)
        {
            return blocked;
        }

        if (request.Operations?.Any(static op => op?.Op == TransactionOpKind.Enqueue) == true
            && await authority.ForwardAsync(HttpContext, db.Database, request, cancellationToken) is { } forwarded)
        {
            return forwarded;
        }

        using var batch = new BatchReservation(HttpContext);
        if (request.Operations is { Count: > 0 and <= DocumentEngine.MaxTransactionOperations } items && !batch.TryReserve(items.Count))
        {
            return BatchReservation.Exceeded();
        }

        var res = await engine.ExecuteTransactionAsync(db.EngineKey, request, cancellationToken);
        return res switch
        {
            TransactionResponse resp => Committed(db, resp, batch),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Committed(AuthorizedDatabase db, TransactionResponse resp, BatchReservation batch)
    {
        batch.Commit(resp.Results.Count);
        foreach (var item in resp.Results)
        {
            if (item.Op == TransactionOpKind.Enqueue)
            {
                queues.Notify(db.EngineKey, item.Collection);
            }
            else if (item.Collection is { Length: > 0 })
            {
                purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, item.Collection, item.Id);
            }
        }

        return DirectJson.Transaction(resp);
    }
}
