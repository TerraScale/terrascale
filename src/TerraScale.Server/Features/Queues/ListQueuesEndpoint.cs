using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union ListQueuesResult(
    QueueListResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed record ListQueuesRequest(
    [property: Description("Queues per page as an integer, 1-100 (default 100).")] string? Limit = null,
    [property: Description("Queue name from the previous page's nextCursor.")] string? Cursor = null);

public sealed class ListQueuesEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues)
    : Endpoint<ListQueuesRequest, ListQueuesResult>
{
    public const int DefaultLimit = 100;

    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase);
        Alias(QueueEndpointSupport.DatabaseBase);
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("List queues");
        Description("Lists the database's queues with ready, delayed, in-flight, dead and expired lease counts, oldest ready and oldest expired lease times, delivery settings and lifetime enqueued and acknowledged totals. Supports limit (1-100) and cursor. Requires the read scope for API keys.");
    }

    public override async ValueTask<ListQueuesResult> HandleAsync(ListQueuesRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        if (!QueueEndpointSupport.TryParseLimit(request.Limit, DefaultLimit, out var limit, out var limitError))
        {
            return limitError!;
        }

        var view = await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken);
        switch (view)
        {
            case TemplateDatabaseRead:
                return new QueueListResponse([]);
            case ApiServiceUnavailable unavailable:
                return unavailable;
            case LiveDatabaseRead:
                break;
        }

        var cursor = request.Cursor is { Length: > 0 } c ? c : null;
        var outcome = await queues.ExecuteAsync(db.EngineKey, new ListQueues(limit, cursor), 0, cancellationToken);
        return outcome switch
        {
            QueueList list => Listed(list),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private ListQueuesResult Listed(QueueList list)
    {
        QueueEndpointSupport.Work(HttpContext, read: list.Queues.Count);
        return new QueueListResponse(list.Queues, list.NextCursor);
    }

    private static ListQueuesResult From(QueueApiError error) => error switch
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
