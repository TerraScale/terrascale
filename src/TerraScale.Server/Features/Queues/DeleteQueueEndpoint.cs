using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union DeleteQueueResult(
    QueueDeletedResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed class DeleteQueueEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues)
    : EndpointWithoutRequest<DeleteQueueResult>
{
    public override void Configure()
    {
        Delete(QueueEndpointSupport.ProjectBase + "/{queue}");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Delete queue");
        Description("Deletes the queue. Returns 409 queue_not_empty when any message remains unless force=true is passed in the query string. Returns 404 queue_not_found when the queue does not exist. Requires the admin scope for API keys.");
    }

    public override async ValueTask<DeleteQueueResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        var rawForce = HttpContext.Request.Query["force"].ToString();
        var force = false;
        if (rawForce.Length > 0 && !bool.TryParse(rawForce, out force))
        {
            return QueueEndpointSupport.BadRequest("force must be true or false.");
        }

        if (await QueueEndpointSupport.ActivateUnionAsync(activation, HttpContext, db, cancellationToken) is { } blocked)
        {
            return From(blocked);
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, new DeleteQueueCommand(QueueEndpointSupport.Queue(HttpContext), force), 0, cancellationToken);
        return outcome switch
        {
            QueueDeleted deleted => Deleted(deleted),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private DeleteQueueResult Deleted(QueueDeleted deleted)
    {
        QueueEndpointSupport.Work(HttpContext, written: Math.Max(1, deleted.DeletedMessages));
        return new QueueDeletedResponse(deleted.Name, true, deleted.DeletedMessages);
    }

    private static DeleteQueueResult From(QueueApiError error) => error switch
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
