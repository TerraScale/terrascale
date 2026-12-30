using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class ReleaseQueueMessagesEndpoint(DatabaseAccess dbAccess, QueueService queues) : Endpoint<QueueAckBatchRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/release");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/release");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Release messages");
        Description("Gives back 1 to 250 received messages that were not worked on, in a single commit. They are ready again at once and the delivery does not count as an attempt. Entries whose lease is no longer active are returned in lost. Requires the write scope for API keys.");
        Produces<QueueReleaseResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(QueueAckBatchRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db) { return access.Error!; }
        if (request.Messages is not { Count: > 0 } messages)
        {
            return QueueEndpointSupport.Invalid($"messages must contain 1 to {QueueEndpointSupport.MaxBatchMessages} items.");
        }

        if (!AckQueueBatchEndpoint.TryToItems(messages, "messages", out var items, out var error)) { return QueueEndpointSupport.Invalid(error); }
        var outcome = await queues.ExecuteAsync(db.EngineKey, new ReleaseQueueMessagesCommand(QueueEndpointSupport.Queue(HttpContext), items), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result =>
        {
            if (result is not QueueReleased released) { return null; }
            QueueEndpointSupport.Work(HttpContext, written: released.Released);
            return QueueEndpointSupport.Ok(new QueueReleaseResponse(released.Released, released.Lost));
        }, HttpContext);
    }
}
