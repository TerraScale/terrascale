using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class ConfigureQueueEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues) : Endpoint<QueueConfigureRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/{queue}/configure");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/configure");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Configure queue");
        Description("Creates the queue if needed and sets maxAttempts (1 to 100, default 5) before a message moves to the dead-letter list and visibilitySeconds (1 to 3600, default 30) for how long a received message stays leased. Omitted values keep their current setting. Requires the admin scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<QueueStats>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(QueueConfigureRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (await QueueEndpointSupport.ActivateAsync(activation, HttpContext, db, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        var command = new ConfigureQueueCommand(QueueEndpointSupport.Queue(HttpContext), request.MaxAttempts, request.VisibilitySeconds);
        var outcome = await queues.ExecuteAsync(db.EngineKey, command, 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueStats stats ? Configured(stats) : null);
    }

    private IResult Configured(QueueStats stats)
    {
        QueueEndpointSupport.Work(HttpContext, written: 1);
        return QueueEndpointSupport.Ok(stats);
    }
}
