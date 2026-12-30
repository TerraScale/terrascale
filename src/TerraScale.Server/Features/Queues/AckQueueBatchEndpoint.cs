using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed class AckQueueBatchEndpoint(DatabaseAccess dbAccess, QueueService queues) : Endpoint<QueueAckBatchRequest, IResult>
{
    private const int MaxBufferedBytes = 256 * 1024;

    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/ack/batch");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/ack/batch");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Acknowledge messages");
        Description("Atomically acknowledges 1 to 250 received messages in a single commit. Entries whose lease expired or is no longer active are returned in lost without failing the other acknowledgements. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueAckBatchResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    protected override async ValueTask<Bound<QueueAckBatchRequest>> BindAsync(CancellationToken cancellationToken)
    {
        var request = HttpContext.Request;
        if (request.ContentLength is not (> 0 and <= MaxBufferedBytes) || request.QueryString.HasValue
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
                var parsed = JsonSerializer.Deserialize(body.Span, options.GetTypeInfo<QueueAckBatchRequest>());
                return parsed is null ? new Validation("A JSON request body is required.") : parsed;
            }
            catch (JsonException)
            {
                return new Validation("The JSON request body is invalid.");
            }
        }
    }

    private static bool TryParseSimpleBatch(ReadOnlySpan<byte> utf8, out QueueAckBatchRequest result)
    {
        result = default!;
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }
        if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("messages"u8)) { return false; }
        if (!TryReadItems(ref reader, out var list)) { return false; }
        if (list.Count == 0 || !reader.Read() || reader.TokenType != JsonTokenType.EndObject || reader.Read()) { return false; }
        result = new QueueAckBatchRequest(list);
        return true;
    }

    internal static bool TryReadItems(ref Utf8JsonReader reader, out List<QueueAckBatchItemRequest> list)
    {
        list = [];
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) { return false; }
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) { return true; }
            if (reader.TokenType != JsonTokenType.StartObject || list.Count >= QueueEndpointSupport.MaxBatchMessages) { return false; }
            string? id = null;
            string? lease = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { break; }
                if (reader.TokenType != JsonTokenType.PropertyName) { return false; }
                if (reader.ValueTextEquals("id"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String) { return false; }
                    id = reader.GetString();
                }
                else if (reader.ValueTextEquals("lease"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String) { return false; }
                    lease = reader.GetString();
                }
                else { return false; }
            }
            if (id is null || lease is null) { return false; }
            list.Add(new QueueAckBatchItemRequest(id, lease));
        }

        return false;
    }

    internal static bool TryToItems(IReadOnlyList<QueueAckBatchItemRequest> entries, string field, out AckQueueBatchItem[] items, out string error)
    {
        items = [];
        if (entries.Count > QueueEndpointSupport.MaxBatchMessages)
        {
            error = $"{field} must contain 1 to {QueueEndpointSupport.MaxBatchMessages} items.";
            return false;
        }

        var parsed = new AckQueueBatchItem[entries.Count];
        for (var i = 0; i < parsed.Length; i++)
        {
            var entry = entries[i];
            if (entry is null || string.IsNullOrEmpty(entry.Id) || string.IsNullOrEmpty(entry.Lease))
            {
                error = $"{field}[{i}]: id and lease are required.";
                return false;
            }
            parsed[i] = new AckQueueBatchItem(entry.Id, entry.Lease);
        }

        items = parsed;
        error = "";
        return true;
    }

    internal static List<string> LostIds(AckQueueBatchItem[] items, AckQueueBatchOutcome outcome)
    {
        List<string> lost = [];
        for (var i = 0; i < outcome.Results.Length; i++)
        {
            if (outcome.Results[i] is not QueueMutation) { lost.Add(items[i].Id); }
        }
        return lost;
    }

    public override async ValueTask<IResult> HandleAsync(QueueAckBatchRequest request, CancellationToken cancellationToken)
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

        if (!TryToItems(messages, "messages", out var items, out var error)) { return QueueEndpointSupport.Invalid(error); }

        var outcome = await queues.AckBatchGroupedAsync(db.EngineKey, QueueEndpointSupport.Queue(HttpContext), items, cancellationToken);
        return outcome switch
        {
            AckQueueBatchOutcome ok => WriteBatchResult(HttpContext, items, ok),
            QueueFailure failure => QueueEndpointSupport.Failure(failure, HttpContext),
            StorageFailure storage => RequestAuth.MapEngineError(storage),
        };
    }

    private static IResult WriteBatchResult(HttpContext context, AckQueueBatchItem[] items, AckQueueBatchOutcome ok)
    {
        var lost = LostIds(items, ok);
        QueueEndpointSupport.Work(context, written: ok.AckedCount);
        return DirectJson.Write((ok.AckedCount, lost), static (writer, state) =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("acknowledged"u8, state.AckedCount);
            writer.WriteStartArray("lost"u8);
            for (var i = 0; i < state.lost.Count; i++)
            {
                writer.WriteStringValue(state.lost[i]);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }
}
