using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class AckQueueMessageEndpoint(DatabaseAccess dbAccess, QueueService queues) : Endpoint<QueueSettleRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/ack");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/ack");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Acknowledge message");
        Description("Removes a received message from the queue for good. Send the id and lease from the delivery. Returns 409 lease_lost when the lease expired or the message was received again. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueSettleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<Bound<QueueSettleRequest>> BindAsync(CancellationToken cancellationToken)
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
                if (TryParseSimpleAck(body.Span, out var simple)) { return simple; }
                var options = HttpContext.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
                var parsed = JsonSerializer.Deserialize(body.Span, options.GetTypeInfo<QueueSettleRequest>());
                return parsed is null ? new Validation("A JSON request body is required.") : parsed;
            }
            catch (JsonException)
            {
                return new Validation("The JSON request body is invalid.");
            }
        }
    }

    private static bool TryParseSimpleAck(ReadOnlySpan<byte> utf8, out QueueSettleRequest result)
    {
        result = default!;
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }
        string? id = null;
        string? lease = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (id is null || lease is null) { return false; }
                result = new QueueSettleRequest(id, lease);
                return true;
            }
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
        return false;
    }

    public override ValueTask<IResult> HandleAsync(QueueSettleRequest request, CancellationToken cancellationToken) =>
        QueueEndpointSupport.SettleAsync(dbAccess, queues, HttpContext, request, "ack", cancellationToken);
}
