using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Engine;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class SendQueueBatchEndpoint(DatabaseAccess dbAccess, QueueService queues, Replication.FleetKeyAccess fleet) : Endpoint<QueueBatchRequest, IResult>
{
    private const int MaxBufferedBatchBytes = 2 * 1024 * 1024;

    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/batch");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/batch");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Send messages");
        Description("Each message may include tenant, an internal tenant ID used as a label. A tenant database accepts only its own ID. Atomically adds 1 to 250 messages, each shaped like a single send, and returns one receipt per message in order. Each message counts as one database operation. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueBatchResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    protected override async ValueTask<Bound<QueueBatchRequest>> BindAsync(CancellationToken cancellationToken)
    {
        var request = HttpContext.Request;
        if (request.ContentLength is not (> 0 and <= MaxBufferedBatchBytes) || request.QueryString.HasValue
            || !DirectJson.IsUtf8JsonContentType(request.ContentType))
        {
            return await base.BindAsync(cancellationToken);
        }

        var read = await DirectJson.ReadJsonBodyUtf8Async(HttpContext, cancellationToken);
        if (read is not PooledUtf8Body body)
        {
            return new Validation("The JSON request body is invalid.");
        }

        using (body)
        {
            try
            {
                if (TryParseSimpleBatch(body.Span, out var batch)) { return batch; }
                var options = HttpContext.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
                var parsed = JsonSerializer.Deserialize(body.Span, options.GetTypeInfo<QueueBatchRequest>());
                return parsed is null ? new Validation("A JSON request body is required.") : parsed;
            }
            catch (JsonException)
            {
                return new Validation("The JSON request body is invalid.");
            }
        }
    }

    private static bool TryParseSimpleBatch(ReadOnlySpan<byte> utf8, out QueueBatchRequest result)
    {
        result = default!;
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }
        if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("messages"u8)) { return false; }
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) { return false; }

        Span<int> starts = stackalloc int[QueueEndpointSupport.MaxBatchMessages];
        Span<int> lengths = stackalloc int[QueueEndpointSupport.MaxBatchMessages];
        var count = 0;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) { break; }
            if (reader.TokenType != JsonTokenType.StartObject || count >= QueueEndpointSupport.MaxBatchMessages) { return false; }
            if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("body"u8)) { return false; }
            if (!reader.Read() || reader.TokenType is JsonTokenType.None or JsonTokenType.Comment) { return false; }
            var start = (int)reader.TokenStartIndex;
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }
            var end = (int)reader.BytesConsumed;
            if (end <= start) { return false; }
            if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject) { return false; }
            starts[count] = start;
            lengths[count] = end - start;
            count++;
        }

        if (count == 0 || !reader.Read() || reader.TokenType != JsonTokenType.EndObject || reader.Read()) { return false; }

        var owned = utf8.ToArray();
        var messages = new QueueSendRequest[count];
        for (var i = 0; i < count; i++)
        {
            messages[i] = new QueueSendRequest(default, RawBodyUtf8: owned.AsMemory(starts[i], lengths[i]));
        }
        result = new QueueBatchRequest(messages);
        return true;
    }

    public override async ValueTask<IResult> HandleAsync(QueueBatchRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (request.Messages is not { Count: > 0 and <= QueueEndpointSupport.MaxBatchMessages } messages)
        {
            return QueueEndpointSupport.Invalid($"messages must contain 1 to {QueueEndpointSupport.MaxBatchMessages} items.");
        }

        var sends = new QueueSend[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            if (QueueEndpointSupport.CheckLabel(db, messages[i]?.Tenant, fleet) is { } denied) { return denied; }
            if (!QueueEndpointSupport.TryToSend(messages[i], out sends[i], out var error))
            {
                return QueueEndpointSupport.Invalid($"messages[{i}]: {error}");
            }
        }

        if (sends.Any(static send => send.Tenant is not null)
            && await QueueEndpointSupport.CheckLabelsAsync(HttpContext, db, fleet, cancellationToken) is { } blocked) { return blocked; }
        using var batch = new BatchReservation(HttpContext);
        if (!batch.TryReserve(sends.Length))
        {
            return BatchReservation.Exceeded();
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, new SendQueueCommand(QueueEndpointSupport.Queue(HttpContext), sends), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueSent sent ? Sent(sent, batch) : null);
    }

    private static IResult Sent(QueueSent sent, BatchReservation batch)
    {
        batch.Commit(sent.Messages.Count);
        return DirectJson.Write(sent.Messages, static (writer, messages) =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("messages"u8);
            for (var i = 0; i < messages.Count; i++)
            {
                QueueEndpointSupport.WriteReceipt(writer, messages[i]);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }
}
