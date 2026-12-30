using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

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
        Description("Leases up to limit messages (1 to 100, default 1). With waitMs (up to 30000) the request waits for a message instead of returning an empty list straight away. Each delivery carries a lease that expires after visibilitySeconds; acknowledge, retry or extend it before then, or the message is delivered again. Requires the database write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueReceiveResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    protected override async ValueTask<Bound<QueueReceiveRequest>> BindAsync(CancellationToken cancellationToken)
    {
        var request = HttpContext.Request;
        if (request.ContentLength is not (> 0 and <= 4096) || request.QueryString.HasValue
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
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                result = new QueueReceiveRequest(limit, waitMs, visibilitySeconds);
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
        var outcome = await queues.ExecuteAsync(db.EngineKey, command, request.WaitMs ?? 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueReceived received ? Received(received) : null, HttpContext);
    }

    private IResult Received(QueueReceived received)
    {
        QueueEndpointSupport.Work(HttpContext, read: received.Messages.Count, written: received.Messages.Count);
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
            if (!hasRaw && bodyBytes > 32 * 1024) { return QueueEndpointSupport.Ok(new QueueReceiveResponse(received.Messages)); }
        }
        if (bodyBytes > 32 * 1024)
        {
            var estimated = bodyBytes + received.Messages.Count * 224 + 32;
            var pooled = DirectJson.RentAsyncBuffer(estimated);
            try
            {
                using var writer = new Utf8JsonWriter(pooled, DirectJson.WriterOptions);
                WriteReceivedMessages(writer, received.Messages);
                writer.Flush();
                return DirectJson.RawUtf8(pooled);
            }
            catch
            {
                pooled.Dispose();
                throw;
            }
        }
        return DirectJson.Write(received.Messages, WriteReceivedMessages);
    }

    private static void WriteReceivedMessages(Utf8JsonWriter writer, IReadOnlyList<QueueDelivery> messages)
    {
        writer.WriteStartObject();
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
