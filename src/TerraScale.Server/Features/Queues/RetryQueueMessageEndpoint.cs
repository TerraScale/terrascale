using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class RetryQueueMessageEndpoint(DatabaseAccess dbAccess, QueueService queues) : Endpoint<QueueSettleRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/retry");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/retry");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Retry message");
        Description("Releases a received message so it is delivered again, after delayMs when given. Optional error text (truncated to 2,000 characters) is stored as lastError. A message that reaches the queue's maxAttempts moves to the dead-letter list. Returns 409 lease_lost when the lease expired or the message was received again. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueSettleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(QueueSettleRequest request, CancellationToken cancellationToken) =>
        QueueEndpointSupport.SettleAsync(dbAccess, queues, HttpContext, request, "retry", cancellationToken);
}
