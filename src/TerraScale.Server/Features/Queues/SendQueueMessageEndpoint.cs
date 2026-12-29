using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class SendQueueMessageEndpoint(DatabaseAccess dbAccess, QueueService queues, Replication.FleetKeyAccess fleet) : Endpoint<QueueSendRequest, IResult>
{
    private const int MaxBufferedSendBytes = 512 * 1024;
    private PooledUtf8Body _pooledBody;

    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/send");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/send");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Send message");
        Description("Each message may include tenant, an internal tenant ID used as a label. A tenant database accepts only its own ID. Adds one message to the queue, creating the queue on first use. body is any JSON value up to 256 KiB. Set delayMs or deliverAt to hold the message until later. Messages that share a group are delivered one at a time in order. A deduplicationId seen in the last 24 hours returns the original id with duplicate set to true. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueReceipt>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    protected override async ValueTask<Bound<QueueSendRequest>> BindAsync(CancellationToken cancellationToken)
    {
        var request = HttpContext.Request;
        if (request.ContentLength is not (> 0 and <= MaxBufferedSendBytes) || request.QueryString.HasValue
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
            if (TryParseSimpleSend(body, out var simple))
            {
                _pooledBody = body;
                ownedBody = true;
                return simple;
            }
            var options = HttpContext.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
            var parsed = JsonSerializer.Deserialize(body.Span, options.GetTypeInfo<QueueSendRequest>());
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

    private static bool TryParseSimpleSend(PooledUtf8Body body, out QueueSendRequest result)
    {
        var utf8 = body.Span;
        result = default!;
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }
        if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("body"u8)) { return false; }
        if (!reader.Read() || reader.TokenType is JsonTokenType.None or JsonTokenType.Comment) { return false; }
        var start = (int)reader.TokenStartIndex;
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }
        var end = (int)reader.BytesConsumed;
        if (end <= start) { return false; }
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject || reader.Read()) { return false; }
        result = new QueueSendRequest(default, RawBodyUtf8: body.Memory.Slice(start, end - start));
        return true;
    }

    public override async ValueTask<IResult> HandleAsync(QueueSendRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
            if (access.Database is not { } db)
            {
                return access.Error!;
            }

            if (QueueEndpointSupport.CheckLabel(db, request.Tenant, fleet) is { } denied) { return denied; }
            if (request.Tenant is not null && await QueueEndpointSupport.CheckLabelsAsync(HttpContext, db, fleet, cancellationToken) is { } blocked) { return blocked; }
            if (!QueueEndpointSupport.TryToSend(request, out var send, out var error))
            {
                return QueueEndpointSupport.Invalid(error);
            }

            var command = new SendQueueCommand(QueueEndpointSupport.Queue(HttpContext), [send]);
            var outcome = await queues.ExecuteAsync(db.EngineKey, command, 0, cancellationToken);
            return QueueEndpointSupport.Result(outcome, result => result is QueueSent { Messages: [var receipt] } ? Sent(receipt) : null);
        }
        finally
        {
            _pooledBody.Dispose();
            _pooledBody = default;
        }
    }

    private IResult Sent(QueueReceipt receipt)
    {
        QueueEndpointSupport.Work(HttpContext, written: receipt.Duplicate ? 0 : 1);
        return DirectJson.Write(receipt, QueueEndpointSupport.WriteReceipt);
    }
}
