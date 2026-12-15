using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class ExtendQueueMessageEndpoint(DatabaseAccess dbAccess, QueueService queues) : Endpoint<QueueSettleRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/extend");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/extend");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Extend lease");
        Description("Keeps a received message leased for visibilitySeconds more (1 to 3600, default the queue setting) and returns the new expiresAt. Returns 409 lease_lost when the lease expired or the message was received again. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueSettleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(QueueSettleRequest request, CancellationToken cancellationToken) =>
        QueueEndpointSupport.SettleAsync(dbAccess, queues, HttpContext, request, "extend", cancellationToken);
}
