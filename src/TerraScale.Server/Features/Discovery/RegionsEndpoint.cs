using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Discovery;

public sealed class RegionsEndpoint(ServerConfig config, PeerDiscovery discovery) : EndpointWithoutRequest<IReadOnlyList<RegionPeer>>
{
    public override void Configure()
    {
        Get("/regions");
        AllowAnonymous();
        Tags("Discovery");
    }

    public override ValueTask<IReadOnlyList<RegionPeer>> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(LiveRegions.Snapshot(config, discovery));
}
