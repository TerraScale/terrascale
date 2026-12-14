using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Discovery;

public sealed class RegionsEndpoint(ServerConfig config, PeerDiscovery discovery, ReplicationLatencyTracker latency) : EndpointWithoutRequest<IReadOnlyList<RegionPeer>>
{
    public override void Configure()
    {
        Get("/regions");
        AllowAnonymous();
        Tags("Discovery");
        Summary("List regions");
        Description("Lists available regions, their public endpoints and service status. For every other region, replication reports how long changes written there took to become readable in the answering region over the last five minutes.");
    }

    public override ValueTask<IReadOnlyList<RegionPeer>> HandleAsync(CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        var regions = LiveRegions.Snapshot(config, discovery);
        var withLag = new RegionPeer[regions.Count];
        for (var i = 0; i < regions.Count; i++)
        {
            withLag[i] = regions[i] with { Replication = latency.Lag(regions[i].Region) };
        }

        return ValueTask.FromResult<IReadOnlyList<RegionPeer>>(withLag);
    }
}
