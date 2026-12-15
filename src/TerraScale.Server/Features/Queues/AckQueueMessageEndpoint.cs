using TerraScale.Endpoints;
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

    public override ValueTask<IResult> HandleAsync(QueueSettleRequest request, CancellationToken cancellationToken) =>
        QueueEndpointSupport.SettleAsync(dbAccess, queues, HttpContext, request, "ack", cancellationToken);
}
