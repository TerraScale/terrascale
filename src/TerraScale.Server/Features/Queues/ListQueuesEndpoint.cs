using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class ListQueuesEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase);
        Alias(QueueEndpointSupport.DatabaseBase);
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("List queues");
        Description("Lists the database's queues with ready, delayed, in-flight and dead message counts, the oldest ready message time, delivery settings and lifetime enqueued and acknowledged totals. Requires the read scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (await QueueEndpointSupport.TemplateAsync(reads, db, static () => QueueEndpointSupport.Ok(new QueueListResponse([])), cancellationToken) is { } template)
        {
            return template;
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, new ListQueues(), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueList list ? Listed(list) : null);
    }

    private IResult Listed(QueueList list)
    {
        QueueEndpointSupport.Work(HttpContext, read: list.Queues.Count);
        return QueueEndpointSupport.Ok(new QueueListResponse(list.Queues));
    }
}
