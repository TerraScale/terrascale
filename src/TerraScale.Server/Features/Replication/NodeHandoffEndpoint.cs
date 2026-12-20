using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class NodeHandoffEndpoint(PeerAuth peerAuth, ReplicationCoordinator coordinator) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/replication/handoff");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<HandoffReport>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Results.Json(await coordinator.DescribeHandoffAsync(cancellationToken), ServerJson.Options),
        };
}

public sealed class SealLocalWritesEndpoint(PeerAuth peerAuth, ReplicationCoordinator coordinator) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/internal/replication/retire");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<RetirementState>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status500InternalServerError);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => RetirementResults.From(coordinator.SealLocalWrites()),
        });
}

public sealed class UnsealLocalWritesEndpoint(PeerAuth peerAuth, ReplicationCoordinator coordinator) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/internal/replication/retire");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<RetirementState>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status500InternalServerError);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => RetirementResults.From(coordinator.UnsealLocalWrites()),
        });
}

internal static class RetirementResults
{
    public static IResult From(RetirementOutcome outcome) => outcome switch
    {
        LocalWritesSealed sealedWrites => Results.Json(new RetirementState(true, sealedWrites.SealedAtMs), ServerJson.Options),
        LocalWritesOpen => Results.Json(new RetirementState(false, null), ServerJson.Options),
        RetirementMarkerFailed failed => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "seal_marker_failed", failed.Detail),
    };
}
