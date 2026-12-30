using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed class ReceiveQueueMessagesEndpoint(DatabaseAccess dbAccess, QueueService queues) : Endpoint<QueueReceiveRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/receive");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/receive");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Receive messages");
        Description("Leases up to limit messages (1 to 250, default 1). With waitMs (up to 30000) the request waits for a message instead of returning an empty list straight away. Each delivery carries a lease that expires after visibilitySeconds; acknowledge, retry or extend it before then, or the message is delivered again. Pass ack, 0 to 250 entries of id and lease, to acknowledge handled messages in the same commit before new ones are leased; the answer then also has acknowledged and lost. Requires the database write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueReceiveResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    protected override async ValueTask<Bound<QueueReceiveRequest>> BindAsync(CancellationToken cancellationToken)
    {
        var request = HttpContext.Request;
        if (request.ContentLength is not (> 0 and <= 256 * 1024) || request.QueryString.HasValue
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
                if (TryParseSimpleReceive(body.Span, out var simple)) { return simple; }
                var options = HttpContext.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
                var parsed = JsonSerializer.Deserialize(body.Span, options.GetTypeInfo<QueueReceiveRequest>());
                return parsed is null ? new QueueReceiveRequest() : parsed;
            }
            catch (JsonException)
            {
                return new Validation("The JSON request body is invalid.");
            }
        }
    }

    private static bool TryParseSimpleReceive(ReadOnlySpan<byte> utf8, out QueueReceiveRequest result)
    {
        result = default!;
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }
        int? limit = null;
        int? waitMs = null;
        int? visibilitySeconds = null;
        List<QueueAckBatchItemRequest>? ack = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                result = new QueueReceiveRequest(limit, waitMs, visibilitySeconds, ack);
                return true;
            }
            if (reader.TokenType != JsonTokenType.PropertyName) { return false; }
            if (reader.ValueTextEquals("limit"u8))
            {
                if (!reader.Read()) { return false; }
                if (reader.TokenType == JsonTokenType.Null) { limit = null; continue; }
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var v)) { return false; }
                limit = v;
            }
            else if (reader.ValueTextEquals("waitMs"u8))
            {
                if (!reader.Read()) { return false; }
                if (reader.TokenType == JsonTokenType.Null) { waitMs = null; continue; }
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var v)) { return false; }
                waitMs = v;
            }
            else if (reader.ValueTextEquals("visibilitySeconds"u8))
            {
                if (!reader.Read()) { return false; }
                if (reader.TokenType == JsonTokenType.Null) { visibilitySeconds = null; continue; }
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var v)) { return false; }
                visibilitySeconds = v;
            }
            else if (reader.ValueTextEquals("ack"u8))
            {
                if (ack is not null || !AckQueueBatchEndpoint.TryReadItems(ref reader, out ack)) { return false; }
            }
            else { return false; }
        }
        return false;
    }

    public override async ValueTask<IResult> HandleAsync(QueueReceiveRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (request.WaitMs is < 0 or > QueueService.MaxWaitMs)
        {
            QueueEndpointSupport.NoStore(HttpContext);
            return QueueEndpointSupport.Invalid($"waitMs must be between 0 and {QueueService.MaxWaitMs}.");
        }

        var command = new ReceiveQueueCommand(QueueEndpointSupport.Queue(HttpContext), request.Limit ?? 1, request.VisibilitySeconds) { RawBodyOnly = true };
        if (request.Ack is { Count: > 0 } acks)
        {
            if (!AckQueueBatchEndpoint.TryToItems(acks, "ack", out var items, out var error)) { return QueueEndpointSupport.Invalid(error); }
            return await queues.ExchangeAsync(db.EngineKey, items, command, request.WaitMs ?? 0, cancellationToken) switch
            {
                QueueExchanged exchanged => Received(exchanged.Received, exchanged.Acked, items),
                QueueFailure failure => QueueEndpointSupport.Failure(failure, HttpContext),
                StorageFailure storage => RequestAuth.MapEngineError(storage),
            };
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, command, request.WaitMs ?? 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueReceived received ? Received(received) : null, HttpContext);
    }

    private IResult Received(QueueReceived received, AckQueueBatchOutcome? acked = null, AckQueueBatchItem[]? items = null)
    {
        QueueEndpointSupport.Work(HttpContext, read: received.Messages.Count, written: received.Messages.Count + (acked?.AckedCount ?? 0));
        var settled = acked is null ? null : new Settled(acked.AckedCount, AckQueueBatchEndpoint.LostIds(items!, acked));
        var bodyBytes = 0;
        var hasRaw = false;
        for (var i = 0; i < received.Messages.Count; i++)
        {
            var m = received.Messages[i];
            if (m.RawBodyUtf8 is { } raw)
            {
                hasRaw = true;
                bodyBytes += raw.Length;
            }
            else
            {
                bodyBytes += JsonMarshal.GetRawUtf8Value(m.Body).Length;
            }
            if (!hasRaw && bodyBytes > 32 * 1024) { return QueueEndpointSupport.Ok(new QueueReceiveResponse(received.Messages, settled?.Acknowledged, settled?.Lost)); }
        }
        if (bodyBytes > 32 * 1024)
        {
            var estimated = bodyBytes + received.Messages.Count * 224 + 32;
            var pooled = DirectJson.RentAsyncBuffer(estimated);
            try
            {
                using var writer = new Utf8JsonWriter(pooled, DirectJson.WriterOptions);
                WriteReceivedMessages(writer, (received.Messages, settled));
                writer.Flush();
                return DirectJson.RawUtf8(pooled);
            }
            catch
            {
                pooled.Dispose();
                throw;
            }
        }
        return DirectJson.Write((received.Messages, settled), WriteReceivedMessages);
    }

    private sealed record Settled(int Acknowledged, List<string> Lost);

    private static void WriteReceivedMessages(Utf8JsonWriter writer, (IReadOnlyList<QueueDelivery> Messages, Settled? Settled) answer)
    {
        var (messages, settled) = answer;
        writer.WriteStartObject();
        if (settled is not null)
        {
            writer.WriteNumber("acknowledged"u8, settled.Acknowledged);
            writer.WriteStartArray("lost"u8);
            for (var i = 0; i < settled.Lost.Count; i++) { writer.WriteStringValue(settled.Lost[i]); }
            writer.WriteEndArray();
        }
        writer.WriteStartArray("messages"u8);
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            writer.WriteStartObject();
            writer.WriteString("id"u8, message.Id);
            writer.WritePropertyName("body"u8);
            if (message.RawBodyUtf8 is { } raw) { writer.WriteRawValue(raw, skipInputValidation: true); }
            else { message.Body.WriteTo(writer); }
            if (message.Tenant is { } tenant) { writer.WriteString("tenant"u8, tenant); }
            if (message.Group is { } group) { writer.WriteString("group"u8, group); }
            writer.WriteNumber("attempt"u8, message.Attempt);
            writer.WriteString("enqueuedAt"u8, message.EnqueuedAt);
            writer.WriteString("lease"u8, message.Lease);
            writer.WriteString("expiresAt"u8, message.ExpiresAt);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
