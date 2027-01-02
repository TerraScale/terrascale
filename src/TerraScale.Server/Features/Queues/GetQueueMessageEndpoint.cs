using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union GetQueueMessageResult(
    QueueMessageInfo,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed class GetQueueMessageEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues)
    : EndpointWithoutRequest<GetQueueMessageResult>
{
    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase + "/{queue}/messages/{id}");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/messages/{id}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Get queue message");
        Description("Returns one queue message without leasing it, changing attempts or returning its lease token. Returns 404 queue_not_found or 404 message_not_found when absent. Requires the read scope for API keys.");
    }

    public override async ValueTask<GetQueueMessageResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        var queue = QueueEndpointSupport.Queue(HttpContext);
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        if (string.IsNullOrEmpty(id))
        {
            return QueueEndpointSupport.BadRequest("Message id is required.");
        }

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

        var outcome = await queues.ExecuteAsync(db.EngineKey, new GetQueueMessageCommand(queue, id), 0, cancellationToken);
        return outcome switch
        {
            QueueMessageInfo info => Found(info),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private GetQueueMessageResult Found(QueueMessageInfo info)
    {
        QueueEndpointSupport.Work(HttpContext, read: 1);
        return info;
    }

    private static GetQueueMessageResult From(QueueApiError error) => error switch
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
