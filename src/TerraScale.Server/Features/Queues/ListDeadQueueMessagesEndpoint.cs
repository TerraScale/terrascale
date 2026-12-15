using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class ListDeadQueueMessagesEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase + "/{queue}/dead");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/dead");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("List dead messages");
        Description("Lists the first 100 messages that used up their delivery attempts, oldest first. Replay one to deliver it again. Requires the read scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueDeadResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (await QueueEndpointSupport.TemplateAsync(reads, db, static () => QueueEndpointSupport.Ok(new QueueDeadResponse([])), cancellationToken) is { } template)
        {
            return template;
        }

        var outcome = await queues.ExecuteAsync(db.EngineKey, new DeadQueueCommand(QueueEndpointSupport.Queue(HttpContext)), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueDead dead ? Listed(dead) : null);
    }

    private IResult Listed(QueueDead dead)
    {
        QueueEndpointSupport.Work(HttpContext, read: dead.Messages.Count);
        return QueueEndpointSupport.Ok(new QueueDeadResponse(dead.Messages));
    }
}
