using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed class DispatchQueueEndpoint(PeerAuth auth, PeerDiscovery peers, QueueDispatcher dispatcher) : Endpoint<JobCommand, IResult>
{
    public override void Configure()
    {
        Post(QueueDispatcher.PeerPath);
        AuthenticateInHandler();
        Tags("Queues");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(JobCommand request, CancellationToken cancellationToken)
    {
        var fromNode = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        return auth.Verify(HttpContext) switch
        {
            PeerAuthorized when peers.Find(fromNode) is not null =>
                await dispatcher.ReceiveAsync(request, fromNode, cancellationToken),
            PeerAuthorized or PeerUnauthorized or PeerRefused => Results.NotFound(),
        };
    }
}

public sealed class EnqueueProjectJobEndpoint(RequestAuth auth, QueueDispatcher dispatcher) : Endpoint<EnqueueJobRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/queues/{queue}/jobs");
        AuthenticateInHandler();
        Tags("Queues");
        Summary("Enqueue a job");
        Description("Queue one JSON payload with a unique key and optional delay. Requires write access.");
        Produces<QueueJob>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(EnqueueJobRequest request, CancellationToken cancellationToken) =>
        dispatcher.HandleAsync(HttpContext, auth,
            new JobCommand("", DatabaseAccess.RouteValue(HttpContext, "queue"), Enqueue: request), cancellationToken);
}

public sealed class LeaseProjectJobEndpoint(RequestAuth auth, QueueDispatcher dispatcher) : Endpoint<LeaseJobRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/queues/{queue}/lease");
        AuthenticateInHandler();
        Tags("Queues");
        Summary("Lease the oldest available job");
        Description("Returns a payload and a temporary receipt, or an empty lease. Requires admin access.");
        Produces<JobLease>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(LeaseJobRequest request, CancellationToken cancellationToken) =>
        dispatcher.HandleAsync(HttpContext, auth,
            new JobCommand("", DatabaseAccess.RouteValue(HttpContext, "queue"), Lease: request), cancellationToken);
}

public sealed class GetProjectJobEndpoint(RequestAuth auth, QueueDispatcher dispatcher) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/queues/{queue}/jobs/{jobId}");
        AuthenticateInHandler();
        Tags("Queues");
        Summary("Check a job");
        Description("Read job status without its payload or lease receipt. Requires read access.");
        Produces<QueueJob>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        dispatcher.HandleAsync(HttpContext, auth,
            new JobCommand("", DatabaseAccess.RouteValue(HttpContext, "queue"), DatabaseAccess.RouteValue(HttpContext, "jobId")), cancellationToken);
}

public sealed class CompleteProjectJobEndpoint(RequestAuth auth, QueueDispatcher dispatcher) : Endpoint<CompleteJobRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/queues/{queue}/jobs/{jobId}/complete");
        AuthenticateInHandler();
        Tags("Queues");
        Summary("Complete a leased job");
        Description("Acknowledge completion with the current receipt. Requires admin access.");
        Produces<QueueJob>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CompleteJobRequest request, CancellationToken cancellationToken) =>
        dispatcher.HandleAsync(HttpContext, auth,
            new JobCommand("", DatabaseAccess.RouteValue(HttpContext, "queue"), DatabaseAccess.RouteValue(HttpContext, "jobId"), Complete: request), cancellationToken);
}

public sealed class ReleaseProjectJobEndpoint(RequestAuth auth, QueueDispatcher dispatcher) : Endpoint<ReleaseJobRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/queues/{queue}/jobs/{jobId}/release");
        AuthenticateInHandler();
        Tags("Queues");
        Summary("Release a leased job");
        Description("Hand work back to the queue with an optional retry delay. Requires admin access.");
        Produces<QueueJob>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(ReleaseJobRequest request, CancellationToken cancellationToken) =>
        dispatcher.HandleAsync(HttpContext, auth,
            new JobCommand("", DatabaseAccess.RouteValue(HttpContext, "queue"), DatabaseAccess.RouteValue(HttpContext, "jobId"), Release: request), cancellationToken);
}

public sealed class CancelProjectJobEndpoint(RequestAuth auth, QueueDispatcher dispatcher) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/queues/{queue}/jobs/{jobId}/cancel");
        AuthenticateInHandler();
        Tags("Queues");
        Summary("Cancel a pending job");
        Description("Cancel work that has not been completed. Requires admin access.");
        Produces<QueueJob>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        dispatcher.HandleAsync(HttpContext, auth,
            new JobCommand("", DatabaseAccess.RouteValue(HttpContext, "queue"), DatabaseAccess.RouteValue(HttpContext, "jobId"), Cancel: true), cancellationToken);
}

public sealed class SendEmailProjectJobEndpoint(RequestAuth auth, QueueDispatcher dispatcher) : Endpoint<ProjectEmailRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/email");
        AuthenticateInHandler();
        Tags("Email");
        Summary("Queue a transactional email");
        Description("Use a project mail transport configured by the operator. Requires admin access.");
        Produces<QueueJob>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(ProjectEmailRequest request, CancellationToken cancellationToken) =>
        dispatcher.HandleAsync(HttpContext, auth,
            new JobCommand("", ProjectMail.Queue, Email: request), cancellationToken);
}
