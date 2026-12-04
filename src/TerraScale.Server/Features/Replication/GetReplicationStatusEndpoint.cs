using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Replication;

public sealed class GetReplicationStatusEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    ReplicationWireMetrics metrics) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/replication/status");
        AuthenticateInHandler();
        Tags("Replication");
        Produces<ReplicationStatusResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerAuthorized => await StatusAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> StatusAsync(CancellationToken cancellationToken)
    {
        var status = await coordinator.GetStatusAsync(cancellationToken);
        return ReplicationPayloadResult.Create(
            HttpContext,
            status with { Compression = metrics.Summarize() },
            ReplicationJsonContext.Default.ReplicationStatusResponse,
            ReplicationWireKind.Control,
            metrics);
    }
}
