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
        Description("Lists available regions, their public endpoints and service status. For every other region, replication reports how long changes written there took to become readable in the answering region (p50, p95 and the latest change, over the samples kept from the last five minutes; windowSeconds is the span those samples cover), behindMs as how long the oldest change known to be waiting for this region has been waiting (0 when caught up, absent when the region cannot be reached), and transport as the status round trip and estimated clock offset to that region.");
        Produces<IReadOnlyList<RegionPeer>>();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(LiveRegions.GetRegionsResult(config, discovery, latency, timeProvider ?? TimeProvider.System));
}
