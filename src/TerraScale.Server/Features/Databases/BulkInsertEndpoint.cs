using System.Text;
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

public sealed class BulkInsertEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue, LargeWriteTurns turns) : EndpointWithoutRequest<IResult>
{
    public const int MaxDocuments = DocumentEngine.MaxTransactionOperations;

    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/bulk/insert");
        Alias("/databases/{database}/collections/{collection}/bulk/insert");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Bulk insert documents");
        Description($"Atomically inserts 1-{MaxDocuments} JSON object documents (body up to 32 MiB) in one transaction: every document is created or none are. An error names the document that failed in operation. Above 250 documents or a body of 2 MiB, more than 5 s of writer time rolls everything back with 422 transaction_timeout, which must not be retried unchanged. Each document may carry its own id. Each inserted document counts as one database operation. A rollback counts as zero. Requires the write scope.");
        Accepts<BulkInsertRequest>("application/json");
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<BulkInsertResponse>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db when PlatformGuards.CheckLedgerWrite(db, collection) is { } blocked => blocked,
            AuthorizedDatabase db => await ReadAndInsertAsync(db, collection, cancellationToken),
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

    private async ValueTask<IResult> ReadAndInsertAsync(AuthorizedDatabase db, string collection, CancellationToken cancellationToken)
    {
        var bodyOutcome = await DirectJson.ReadJsonBodyUtf8Async(HttpContext, cancellationToken);
        return bodyOutcome switch
        {
            IResult error => error,
            PooledUtf8Body body => await InsertBodyAsync(db, collection, body, cancellationToken),
        };
    }

    private async ValueTask<IResult> InsertBodyAsync(AuthorizedDatabase db, string collection, PooledUtf8Body body, CancellationToken cancellationToken)
    {
        using (body)
        {
            if (TrySliceDocumentsUtf8(body.Memory, out var slices, out var validationError, out var fallback))
            {
                return await InsertUtf8Async(db, collection, slices!, cancellationToken);
            }

            if (!fallback)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", validationError!);
            }

            BulkInsertRequest? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<BulkInsertRequest>(body.Span, ServerJson.Options);
            }
            catch (JsonException)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "The JSON request body is invalid.");
            }

            if (parsed is null)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "A JSON request body is required.");
            }

            return Prepare(collection, parsed.Documents) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                TransactionRequest transaction => await InsertAsync(db, collection, transaction, cancellationToken),
            };
        }
    }

    private static bool TrySliceDocumentsUtf8(
        ReadOnlyMemory<byte> rawBody,
        out List<ReadOnlyMemory<byte>>? slices,
        out string? error,
        out bool fallback)
    {
        slices = null;
        error = null;
        fallback = false;
        try
        {
            var reader = new Utf8JsonReader(rawBody.Span);
            if (!reader.Read())
            {
                error = "The JSON request body is invalid.";
                return false;
            }

            if (reader.TokenType == JsonTokenType.Null)
            {
                error = "A JSON request body is required.";
                return false;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "The JSON request body must be an object.";
                return false;
            }

            var foundDocuments = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "The JSON request body is invalid.";
                    return false;
                }

                var isDocuments = !reader.ValueIsEscaped
                    ? Ascii.EqualsIgnoreCase(reader.ValueSpan, "documents"u8)
                    : string.Equals(reader.GetString(), "documents", StringComparison.OrdinalIgnoreCase);

                if (!reader.Read())
                {
                    error = "The JSON request body is invalid.";
                    return false;
                }

                if (!isDocuments)
                {
                    reader.Skip();
                    continue;
                }

                if (foundDocuments)
                {
                    fallback = true;
                    return false;
                }

                foundDocuments = true;
                if (reader.TokenType == JsonTokenType.Null)
                {
                    error = $"documents must contain between 1 and {MaxDocuments} documents.";
                    return false;
                }

                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "The value of 'documents' is invalid.";
                    return false;
                }

                slices = [];
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray)
                    {
                        break;
                    }

                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = $"documents[{slices.Count}] must be a JSON object.";
                        return false;
                    }

                    if (slices.Count >= MaxDocuments)
                    {
                        error = $"documents must contain between 1 and {MaxDocuments} documents.";
                        return false;
                    }

                    var start = (int)reader.TokenStartIndex;
                    reader.Skip();
                    var end = (int)reader.BytesConsumed;
                    slices.Add(rawBody.Slice(start, end - start));
                }
            }

            if (reader.Read())
            {
                error = "The JSON request body is invalid.";
                return false;
            }

            if (!foundDocuments || slices is not { Count: > 0 })
            {
                error = $"documents must contain between 1 and {MaxDocuments} documents.";
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            error = "The JSON request body is invalid.";
            return false;
        }
    }

    private async ValueTask<IResult> InsertUtf8Async(AuthorizedDatabase db, string collection, List<ReadOnlyMemory<byte>> payloadsUtf8, CancellationToken cancellationToken)
    {
        using var batch = new BatchReservation(HttpContext);
        if (!batch.TryReserve(payloadsUtf8.Count))
        {
            return BatchReservation.Exceeded();
        }

        return await LargeWrites.InTurnAsync(await turns.EnterAsync(db.Project.Id, payloadsUtf8.Count, cancellationToken), async () =>
        {
            var trace = new TransactionTrace { Limited = LargeWrites.IsLimited(HttpContext, payloadsUtf8.Count) };
            return MapTransactionOutcome(db, collection, await engine.InsertBatchUtf8Async(db.EngineKey, collection, payloadsUtf8, trace, cancellationToken), batch, trace);
        });
    }

    private async ValueTask<IResult> InsertAsync(AuthorizedDatabase db, string collection, TransactionRequest transaction, CancellationToken cancellationToken)
    {
        using var batch = new BatchReservation(HttpContext);
        if (!batch.TryReserve(transaction.Operations.Count))
        {
            return BatchReservation.Exceeded();
        }

        return await LargeWrites.InTurnAsync(await turns.EnterAsync(db.Project.Id, transaction.Operations.Count, cancellationToken), async () =>
        {
            var trace = new TransactionTrace { Limited = LargeWrites.IsLimited(HttpContext, transaction.Operations.Count) };
            return MapTransactionOutcome(db, collection, await engine.ExecuteTransactionAsync(db.EngineKey, transaction, trace, cancellationToken), batch, trace);
        });
    }

    private IResult MapTransactionOutcome(AuthorizedDatabase db, string collection, TransactionOutcome res, BatchReservation batch, TransactionTrace trace) => res switch
    {
        TransactionResponse resp => Inserted(db, collection, resp, batch),
        CollectionNotFound nf => At(RequestAuth.MapEngineError(nf), collection, trace),
        DocumentNotFound dnf => At(RequestAuth.MapEngineError(dnf), collection, trace),
        EngineValidationFailure v => At(RequestAuth.MapEngineError(v), collection, trace),
        UniqueConstraintFailure u => At(RequestAuth.MapEngineError(u), collection, trace),
        ForeignKeyFailure fk => At(RequestAuth.MapEngineError(fk), collection, trace),
        StorageFailure s => RequestAuth.MapEngineError(s),
    };

    private static IResult At(IResult error, string collection, TransactionTrace trace) =>
        error is ApiErrorResult result && trace.Operation is { } index ? result.At(new ApiErrorOperation(index, collection, null)) : error;

    private IResult Inserted(AuthorizedDatabase db, string collection, TransactionResponse resp, BatchReservation batch)
    {
        batch.Commit(resp.Results.Count);
        purgeQueue.EnqueueCollection(db.Project.Id, db.Database.Name, collection);
        return DirectJson.BulkInsert(resp);
    }
}
