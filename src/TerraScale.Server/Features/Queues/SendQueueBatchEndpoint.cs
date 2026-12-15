using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Engine;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class SendQueueBatchEndpoint(DatabaseAccess dbAccess, QueueService queues) : Endpoint<QueueBatchRequest, IResult>
{
    private const int MaxBufferedBatchBytes = 2 * 1024 * 1024;

    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/batch");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/batch");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Send messages");
        Description("Atomically adds 1 to 250 messages, each shaped like a single send, and returns one receipt per message in order. Each message counts as one database operation. Requires the write scope for API keys.");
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
            || request.ContentType is not ("application/json" or DirectJson.ContentType))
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
                var root = JsonElement.Parse(body.Span);
                if (SimpleBatch(root) is { } batch) { return batch; }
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

    private static QueueBatchRequest? SimpleBatch(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 1
            || !root.TryGetProperty("messages"u8, out var items) || items.ValueKind != JsonValueKind.Array
            || items.GetArrayLength() is not (> 0 and <= QueueEndpointSupport.MaxBatchMessages))
        {
            return null;
        }

        var messages = new QueueSendRequest[items.GetArrayLength()];
        var index = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.GetPropertyCount() != 1
                || !item.TryGetProperty("body"u8, out var body))
            {
                return null;
            }
            messages[index++] = new QueueSendRequest(body);
        }
        return new QueueBatchRequest(messages);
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
            if (!QueueEndpointSupport.TryToSend(messages[i], out sends[i], out var error))
            {
                return QueueEndpointSupport.Invalid($"messages[{i}]: {error}");
            }
        }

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
