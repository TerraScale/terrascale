using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public readonly union ListQueueMessagesResult(
    QueueMessagesResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed record ListQueueMessagesRequest(
    [property: Description("Message state to browse: ready, delayed, in_flight or dead (default ready).")] string? State = null,
    [property: Description("Messages per page as an integer, 1-100 (default 50).")] string? Limit = null,
    [property: Description("Opaque cursor from the previous page's nextCursor.")] string? Cursor = null);

public sealed class ListQueueMessagesEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues)
    : Endpoint<ListQueueMessagesRequest, ListQueueMessagesResult>
{
    public const int DefaultLimit = 50;

    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase + "/{queue}/messages");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/messages");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Browse queue messages");
        Description("Lists messages in a queue filtered by state (ready, delayed, in_flight or dead), ordered by due time. Never leases messages, never changes attempts and never returns lease tokens. Requires the read scope for API keys.");
    }

    public override async ValueTask<ListQueueMessagesResult> HandleAsync(ListQueueMessagesRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return From(access.Error!.Value);
        }

        var state = string.IsNullOrWhiteSpace(request.State) ? "ready" : request.State.Trim();
        if (!QueueEndpointSupport.IsValidMessageState(state))
        {
            return QueueEndpointSupport.BadRequest("state must be one of ready, delayed, in_flight or dead.");
        }

        if (!QueueEndpointSupport.TryParseLimit(request.Limit, DefaultLimit, out var limit, out var limitError))
        {
            return limitError!;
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

        var cursor = request.Cursor is { Length: > 0 } c ? c : null;
        var outcome = await queues.ExecuteAsync(db.EngineKey, new BrowseQueueMessagesCommand(queue, state, limit, cursor), 0, cancellationToken);
        return outcome switch
        {
            QueueMessagesPage page => Listed(page),
            QueueFailure failure => From(QueueEndpointSupport.MapQueueFailure(failure)),
            StorageFailure storage => From(QueueEndpointSupport.MapStorageFailure(storage)),
            _ => new ApiInternalError("The queue returned an unexpected result.", "internal_error"),
        };
    }

    private ListQueueMessagesResult Listed(QueueMessagesPage page)
    {
        QueueEndpointSupport.Work(HttpContext, read: page.Messages.Count);
        return new QueueMessagesResponse(page.Messages, page.NextCursor);
    }

    private static ListQueueMessagesResult From(QueueApiError error) => error switch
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
