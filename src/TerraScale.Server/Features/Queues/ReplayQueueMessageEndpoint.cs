using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class ReplayQueueMessageEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues) : Endpoint<QueueReplayRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/replay");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/replay");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Replay dead message");
        Description("Moves a dead message back to the queue with a fresh attempt count so it is delivered again. Requires the admin scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueReplayResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(QueueReplayRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (request.Id is not { Length: > 0 } id)
        {
            return QueueEndpointSupport.Invalid("id is required.");
        }

        if (await QueueEndpointSupport.ActivateAsync(activation, HttpContext, db, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, new ReplayQueueCommand(QueueEndpointSupport.Queue(HttpContext), id), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueMutation mutation ? Replayed(mutation) : null);
    }

    private IResult Replayed(QueueMutation mutation)
    {
        QueueEndpointSupport.Work(HttpContext, written: 1);
        return QueueEndpointSupport.Ok(new QueueReplayResponse(mutation.Id));
    }
}
