using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union UpdateQueueResult(
    QueueStats,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed class UpdateQueueEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues)
    : Endpoint<QueueConfigureRequest, UpdateQueueResult>
{
    public override void Configure()
    {
        Patch(QueueEndpointSupport.ProjectBase + "/{queue}");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Update queue settings");
        Description("Creates the queue if needed and sets maxAttempts (1 to 100, default 5) before a message moves to the dead-letter list and visibilitySeconds (1 to 3600, default 30) for how long a received message stays leased. paused stops delivery while sends keep working. deduplicationSeconds (1 to 604800, default 86400) is how long a deduplicationId is remembered, and contentDeduplication treats equal bodies in the same group as duplicates when no deduplicationId is given. maxInFlight (0 to 100000) limits how many messages workers hold at once, and rateLimit (messages per seconds, 1 to 3600) how many are delivered in a period; 0 removes either limit. dropExpired deletes messages whose expiresInMs has passed instead of keeping them as dead letters. Omitted values keep their current setting. Requires the admin scope for API keys.");
    }

    public override async ValueTask<UpdateQueueResult> HandleAsync(QueueConfigureRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        if (await QueueEndpointSupport.ActivateUnionAsync(activation, HttpContext, db, cancellationToken) is { } blocked)
        {
            return From(blocked);
        }

        var command = new ConfigureQueueCommand(QueueEndpointSupport.Queue(HttpContext), request.MaxAttempts, request.VisibilitySeconds,
            new QueueOptionsChange(request.Paused, request.DeduplicationSeconds, request.ContentDeduplication, request.MaxInFlight, request.RateLimit, request.DropExpired));
        var outcome = await queues.ExecuteAsync(db.EngineKey, command, 0, cancellationToken);
        return outcome switch
        {
            QueueStats stats => Updated(stats),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private UpdateQueueResult Updated(QueueStats stats)
    {
        QueueEndpointSupport.Work(HttpContext, written: 1);
        return stats;
    }

    private static UpdateQueueResult From(QueueApiError error) => error switch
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
