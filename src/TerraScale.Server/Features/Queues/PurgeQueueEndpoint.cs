using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union PurgeQueueResult(
    QueuePurgeResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed class PurgeQueueEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues)
    : Endpoint<QueuePurgeRequest, PurgeQueueResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/purge");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/purge");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Purge queue messages");
        Description("Deletes messages in the given state (ready, delayed or dead) in bounded chunks and returns the purged count. In-flight messages are never purged. For dead messages, olderThanSeconds keeps those that died more recently; the age is checked while deleting. limit (1 to 100000) bounds one call, and more is true when messages may be left. Requires the admin scope for API keys.");
    }

    public override async ValueTask<PurgeQueueResult> HandleAsync(QueuePurgeRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        if (!QueueEndpointSupport.IsValidPurgeState(request.State))
        {
            return QueueEndpointSupport.BadRequest("state is required and must be one of ready, delayed or dead.");
        }

        if (request.OlderThanSeconds is < 1 or > PurgeQueueCommand.MaxOlderThanSeconds || (request.OlderThanSeconds is not null && request.State != "dead"))
        {
            return QueueEndpointSupport.BadRequest($"olderThanSeconds must be between 1 and {PurgeQueueCommand.MaxOlderThanSeconds} and needs the state dead.");
        }

        if (request.Limit is < 1 or > PurgeQueueCommand.MaxMessages)
        {
            return QueueEndpointSupport.BadRequest($"limit must be between 1 and {PurgeQueueCommand.MaxMessages}.");
        }

        if (await QueueEndpointSupport.ActivateUnionAsync(activation, HttpContext, db, cancellationToken) is { } blocked)
        {
            return From(blocked);
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, new PurgeQueueCommand(QueueEndpointSupport.Queue(HttpContext), request.State, request.Limit ?? int.MaxValue) { OlderThanSeconds = request.OlderThanSeconds ?? 0 }, 0, cancellationToken);
        return outcome switch
        {
            QueuePurged purged => Purged(purged),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private PurgeQueueResult Purged(QueuePurged purged)
    {
        QueueEndpointSupport.Work(HttpContext, written: purged.Purged);
        return new QueuePurgeResponse(purged.Purged, purged.Done ? null : true);
    }

    private static PurgeQueueResult From(QueueApiError error) => error switch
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
