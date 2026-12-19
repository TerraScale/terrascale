using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Discovery;

public sealed class RegionsEndpoint(
    ServerConfig config,
    PeerDiscovery discovery,
    ReplicationLatencyTracker latency,
    TimeProvider? timeProvider = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/regions");
        AllowAnonymous();
        Tags("Discovery");
        Summary("List regions");
        Description("Lists available regions, their public endpoints and service status. For every other region, replication reports how long changes written there took to become readable in the answering region over the last five minutes.");
        Produces<IReadOnlyList<RegionPeer>>();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(LiveRegions.GetRegionsResult(config, discovery, latency, timeProvider ?? TimeProvider.System));
}
