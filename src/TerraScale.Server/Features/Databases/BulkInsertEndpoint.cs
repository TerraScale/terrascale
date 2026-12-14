using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record BulkInsertRequest(IReadOnlyList<JsonElement> Documents);

public sealed record BulkInsertResponse(IReadOnlyList<StoredDocument> Items, int Count);

public readonly union BulkInsertPrepareOutcome(TransactionRequest, DocumentQueryInvalid);

public sealed class BulkInsertEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue) : Endpoint<BulkInsertRequest, IResult>
{
    public const int MaxDocuments = DocumentEngine.MaxTransactionOperations;

    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/bulk/insert");
        Alias("/databases/{database}/collections/{collection}/bulk/insert");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Bulk insert documents");
        Description($"Atomically inserts 1-{MaxDocuments} JSON object documents in one transaction: every document is created or none are. Each document may carry its own id. Each inserted document counts as one database operation. A rollback counts as zero. Requires the write scope.");
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<BulkInsertResponse>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(BulkInsertRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db when PlatformGuards.CheckLedgerWrite(db, collection) is { } blocked => blocked,
            AuthorizedDatabase db => Prepare(collection, request.Documents) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                TransactionRequest transaction => await InsertAsync(db, collection, transaction, cancellationToken),
            },
        };
    }

    public static BulkInsertPrepareOutcome Prepare(string collection, IReadOnlyList<JsonElement>? documents)
    {
        if (documents is not { Count: > 0 and <= MaxDocuments })
        {
            return new DocumentQueryInvalid($"documents must contain between 1 and {MaxDocuments} documents.");
        }

        var operations = new TransactionOperation[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            if (documents[i].ValueKind != JsonValueKind.Object)
            {
                return new DocumentQueryInvalid($"documents[{i}] must be a JSON object.");
            }

            operations[i] = new TransactionOperation(TransactionOpKind.Create, collection, Data: documents[i]);
        }

        return new TransactionRequest(operations);
    }

    private async ValueTask<IResult> InsertAsync(AuthorizedDatabase db, string collection, TransactionRequest transaction, CancellationToken cancellationToken)
    {
        using var batch = new BatchReservation(HttpContext);
        if (!batch.TryReserve(transaction.Operations.Count))
        {
            return BatchReservation.Exceeded();
        }

        var res = await engine.ExecuteTransactionAsync(db.EngineKey, transaction, cancellationToken);
        return res switch
        {
            TransactionResponse resp => Inserted(db, collection, resp, batch),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
            ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Inserted(AuthorizedDatabase db, string collection, TransactionResponse resp, BatchReservation batch)
    {
        batch.Commit(resp.Results.Count);
        purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        return DirectJson.BulkInsert(resp);
    }
}
