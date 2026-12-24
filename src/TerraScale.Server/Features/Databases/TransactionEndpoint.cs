using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class TransactionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue, DatabaseCatchUp catchUp) : Endpoint<TransactionRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/transactions");
        Alias("/databases/{database}/transactions");
        AuthenticateInHandler();
        Tags("Transactions");
        Summary("Run transaction");
        Description("Atomically applies up to 250 Create, Update, Upsert and Delete operations across collections; all succeed or none do. Each committed transaction item counts as one database operation. A rollback counts as zero. Requires the write scope for API keys.");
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

        using var batch = new BatchReservation(HttpContext);
        if (request.Operations is { Count: > 0 and <= DocumentEngine.MaxTransactionOperations } items && !batch.TryReserve(items.Count))
        {
            return BatchReservation.Exceeded();
        }

        var (res, refused) = await RunAsync(db.EngineKey, request, cancellationToken);
        if (refused is { } undecided)
        {
            return DatabaseCatchUp.Refusal(HttpContext, undecided);
        }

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

    private async ValueTask<(TransactionOutcome Outcome, PeersUndecided? Refused)> RunAsync(string databaseKey, TransactionRequest request, CancellationToken cancellationToken)
    {
        var outcome = await engine.ExecuteTransactionAsync(databaseKey, request, cancellationToken);
        HashSet<string>? sought = null;
        while (outcome is CollectionNotFound missing && (sought ??= new HashSet<string>(StringComparer.Ordinal)).Add(missing.Name))
        {
            switch (await catchUp.FindCollectionAsync(databaseKey, missing.Name, cancellationToken))
            {
                case PeersUndecided undecided:
                    return (outcome, undecided);
                case true:
                    outcome = await engine.ExecuteTransactionAsync(databaseKey, request, cancellationToken);
                    break;
                case false:
                    break;
            }
        }

        return (outcome, null);
    }

    private IResult Committed(AuthorizedDatabase db, TransactionResponse resp, BatchReservation batch)
    {
        batch.Commit(resp.Results.Count);
        foreach (var item in resp.Results)
        {
            if (item.Collection is { Length: > 0 })
            {
                purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, item.Collection, item.Id);
            }
        }

        return DirectJson.Transaction(resp);
    }
}
