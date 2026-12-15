using System.Runtime.InteropServices;
using TerraScale.Endpoints;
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
        Description("Leases up to limit messages (1 to 100, default 1). With waitMs (up to 30000) the request waits for a message instead of returning an empty list straight away. Each delivery carries a lease that expires after visibilitySeconds; acknowledge, retry or extend it before then, or the message is delivered again. Requires the read and write scopes for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueReceiveResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(QueueReceiveRequest request, CancellationToken cancellationToken)
    {
        if (request.WaitMs is < 0 or > QueueService.MaxWaitMs)
        {
            QueueEndpointSupport.NoStore(HttpContext);
            return QueueEndpointSupport.Invalid($"waitMs must be between 0 and {QueueService.MaxWaitMs}.");
        }

        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        var command = new ReceiveQueueCommand(QueueEndpointSupport.Queue(HttpContext), request.Limit ?? 1, request.VisibilitySeconds);
        var outcome = await queues.ExecuteAsync(db.EngineKey, command, request.WaitMs ?? 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueReceived received ? Received(received) : null);
    }

    private IResult Received(QueueReceived received)
    {
        QueueEndpointSupport.Work(HttpContext, read: received.Messages.Count, written: received.Messages.Count);
        var bodyBytes = 0;
        for (var i = 0; i < received.Messages.Count; i++)
        {
            bodyBytes += JsonMarshal.GetRawUtf8Value(received.Messages[i].Body).Length;
            if (bodyBytes > 32 * 1024) { return QueueEndpointSupport.Ok(new QueueReceiveResponse(received.Messages)); }
        }
        return DirectJson.Write(received.Messages, static (writer, messages) =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("messages"u8);
            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, message.Id);
                writer.WritePropertyName("body"u8);
                message.Body.WriteTo(writer);
                if (message.Group is { } group) { writer.WriteString("group"u8, group); }
                writer.WriteNumber("attempt"u8, message.Attempt);
                writer.WriteString("enqueuedAt"u8, message.EnqueuedAt);
                writer.WriteString("lease"u8, message.Lease);
                writer.WriteString("expiresAt"u8, message.ExpiresAt);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }
}
