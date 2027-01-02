using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union ReplayQueueResult(
    QueueReplayResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed class ReplayQueueMessageEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues)
    : Endpoint<QueueReplayRequest, ReplayQueueResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/replay");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/replay");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Replay dead messages");
        Description("Moves dead messages back to the queue with a fresh attempt count so they are delivered again. Supply exactly one of id, ids (up to 100) or all: true. Returns the replayed count and any IDs that were not found. Requires the admin scope for API keys.");
    }

    public override async ValueTask<ReplayQueueResult> HandleAsync(QueueReplayRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        var hasId = !string.IsNullOrEmpty(request.Id);
        var hasIds = request.Ids is not null;
        var hasAll = request.All == true;
        if (request.All == false && !hasId && !hasIds)
        {
            return QueueEndpointSupport.BadRequest("Supply exactly one of id, ids or all: true.");
        }
        if ((hasId ? 1 : 0) + (hasIds ? 1 : 0) + (hasAll ? 1 : 0) != 1)
        {
            return QueueEndpointSupport.BadRequest("Supply exactly one of id, ids or all: true.");
        }
        if (request.Ids is { Count: 0 or > 100 })
        {
            return QueueEndpointSupport.BadRequest("ids must contain 1 to 100 message IDs.");
        }

        if (await QueueEndpointSupport.ActivateUnionAsync(activation, HttpContext, db, cancellationToken) is { } blocked)
        {
            return From(blocked);
        }

        var command = new ReplayQueueCommand(QueueEndpointSupport.Queue(HttpContext), request.Id, request.Ids, hasAll);
        var outcome = await queues.ExecuteAsync(db.EngineKey, command, 0, cancellationToken);
        return outcome switch
        {
            QueueReplayed replayed => Replayed(replayed),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private ReplayQueueResult Replayed(QueueReplayed replayed)
    {
        QueueEndpointSupport.Work(HttpContext, written: replayed.Replayed);
        return new QueueReplayResponse(replayed.Replayed, replayed.NotFound);
    }

    private static ReplayQueueResult From(QueueApiError error) => error switch
    {
        ApiBadRequest bad => bad,
        ApiUnauthorized unauthorized => unauthorized,
        ApiForbidden forbidden => forbidden,
        ApiNotFound notFound => notFound,
        ApiConflict conflict => conflict,
        ApiUnprocessableEntity unprocessable => unprocessable,
        ApiServiceUnavailable unavailable => unavailable,
        ApiInternalError internalError => internalError,
        ApiGatewayTimeout timeout => timeout,
    };
}
