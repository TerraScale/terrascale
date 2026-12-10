using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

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
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ReplicationStatusResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await StatusAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> StatusAsync(CancellationToken cancellationToken)
    {
        var peerRegion = coordinator.ResolvePeerRegion(HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString());
        var status = await coordinator.GetStatusAsync(cancellationToken, peerRegion);
        return ReplicationPayloadResult.Create(
            HttpContext,
            status with { Compression = metrics.Summarize() },
            ReplicationWireKind.Control,
            metrics);
    }
}
