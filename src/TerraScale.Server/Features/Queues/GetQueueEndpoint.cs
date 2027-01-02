using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union GetQueueResult(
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

public sealed class GetQueueEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues)
    : EndpointWithoutRequest<GetQueueResult>
{
    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase + "/{queue}");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Get queue");
        Description("Returns counts (including expiredLeases), oldestReadyAt, oldestExpiredLeaseAt, lastReceivedAt on the owning node, delivery settings and lifetime totals for one queue. deadReasons=true adds the number of dead messages per reason (max_attempts, expired, rejected or your own text; the 50 most frequent). Returns 404 queue_not_found when the queue does not exist. Requires the read scope for API keys.");
    }

    public override async ValueTask<GetQueueResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        var queue = QueueEndpointSupport.Queue(HttpContext);
        var view = await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken);
        switch (view)
        {
            case TemplateDatabaseRead:
                return new ApiNotFound($"Queue '{queue}' was not found.", "queue_not_found");
            case ApiServiceUnavailable unavailable:
                return unavailable;
            case LiveDatabaseRead:
                break;
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, new GetQueueCommand(queue, string.Equals(HttpContext.Request.Query["deadReasons"], "true", StringComparison.OrdinalIgnoreCase)), 0, cancellationToken);
        return outcome switch
        {
            QueueStats stats => Found(stats),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private GetQueueResult Found(QueueStats stats)
    {
        QueueEndpointSupport.Work(HttpContext, read: 1);
        return stats;
    }

    private static GetQueueResult From(QueueApiError error) => error switch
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
