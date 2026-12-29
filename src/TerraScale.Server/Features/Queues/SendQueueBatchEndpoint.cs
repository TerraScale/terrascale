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
    private PooledUtf8Body _pooledBody;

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

        var ownedBody = false;
        try
        {
            if (TryParseSimpleBatch(body, out var batch))
            {
                _pooledBody = body;
                ownedBody = true;
                return batch;
            }
            var options = HttpContext.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
            var parsed = JsonSerializer.Deserialize(body.Span, options.GetTypeInfo<QueueBatchRequest>());
            return parsed is null ? new Validation("A JSON request body is required.") : parsed;
        }
        catch (JsonException)
        {
            return new Validation("The JSON request body is invalid.");
        }
        finally
        {
            if (!ownedBody) { body.Dispose(); }
        }
    }

    private static bool TryParseSimpleBatch(PooledUtf8Body body, out QueueBatchRequest result)
    {
        var utf8 = body.Span;
        result = default!;
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }
        if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("messages"u8)) { return false; }
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) { return false; }

        var owned = body.Memory;
        List<QueueSendRequest>? list = null;
        Span<int> starts = stackalloc int[QueueEndpointSupport.MaxBatchMessages];
        Span<int> lengths = stackalloc int[QueueEndpointSupport.MaxBatchMessages];
        var simpleCount = 0;
        var hasMetadata = false;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) { break; }
            if (reader.TokenType != JsonTokenType.StartObject) { return false; }
            var total = (list?.Count ?? 0) + simpleCount;
            if (total >= QueueEndpointSupport.MaxBatchMessages) { return false; }

            var bodyStart = -1;
            var bodyEnd = -1;
            int? delayMs = null;
            string? group = null;
            string? dedupId = null;
            var itemHasMeta = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { break; }
                if (reader.TokenType != JsonTokenType.PropertyName) { return false; }
                if (reader.ValueTextEquals("body"u8))
                {
                    if (bodyStart >= 0 || !reader.Read() || reader.TokenType is JsonTokenType.None or JsonTokenType.Comment) { return false; }
                    bodyStart = (int)reader.TokenStartIndex;
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }
                    bodyEnd = (int)reader.BytesConsumed;
                    if (bodyEnd <= bodyStart) { return false; }
                }
                else if (reader.ValueTextEquals("delayMs"u8))
                {
                    if (!reader.Read()) { return false; }
                    if (reader.TokenType == JsonTokenType.Null) { delayMs = null; continue; }
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var d)) { return false; }
                    delayMs = d;
                    itemHasMeta = true;
                }
                else if (reader.ValueTextEquals("group"u8))
                {
                    if (!reader.Read()) { return false; }
                    if (reader.TokenType == JsonTokenType.Null) { group = null; continue; }
                    if (reader.TokenType != JsonTokenType.String) { return false; }
                    group = reader.GetString();
                    itemHasMeta = true;
                }
                else if (reader.ValueTextEquals("deduplicationId"u8))
                {
                    if (!reader.Read()) { return false; }
                    if (reader.TokenType == JsonTokenType.Null) { dedupId = null; continue; }
                    if (reader.TokenType != JsonTokenType.String) { return false; }
                    dedupId = reader.GetString();
                    itemHasMeta = true;
                }
                else
                {
                    return false;
                }
            }

            if (bodyStart < 0) { return false; }
            if (itemHasMeta || hasMetadata)
            {
                if (!hasMetadata)
                {
                    hasMetadata = true;
                    list = new List<QueueSendRequest>(QueueEndpointSupport.MaxBatchMessages);
                    for (var i = 0; i < simpleCount; i++)
                    {
                        list.Add(new QueueSendRequest(default, RawBodyUtf8: owned.Slice(starts[i], lengths[i])));
                    }
                    simpleCount = 0;
                }
                list!.Add(new QueueSendRequest(default, delayMs, null, dedupId, group, owned.Slice(bodyStart, bodyEnd - bodyStart)));
            }
            else
            {
                starts[simpleCount] = bodyStart;
                lengths[simpleCount] = bodyEnd - bodyStart;
                simpleCount++;
            }
        }

        if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject || reader.Read()) { return false; }

        if (hasMetadata)
        {
            if (list is not { Count: > 0 }) { return false; }
            result = new QueueBatchRequest(list);
            return true;
        }

        if (simpleCount == 0) { return false; }
        var messages = new QueueSendRequest[simpleCount];
        for (var i = 0; i < simpleCount; i++)
        {
            messages[i] = new QueueSendRequest(default, RawBodyUtf8: owned.Slice(starts[i], lengths[i]));
        }
        result = new QueueBatchRequest(messages);
        return true;
    }

    public override async ValueTask<IResult> HandleAsync(QueueBatchRequest request, CancellationToken cancellationToken)
    {
        try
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
        finally
        {
            _pooledBody.Dispose();
            _pooledBody = default;
        }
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
