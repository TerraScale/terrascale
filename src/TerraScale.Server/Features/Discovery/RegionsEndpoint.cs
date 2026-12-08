using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Discovery;

public sealed class RegionsEndpoint(ServerConfig config, PeerDiscovery discovery) : EndpointWithoutRequest<IReadOnlyList<RegionPeer>>
{
    public override void Configure()
    {
        Get("/regions");
        AllowAnonymous();
        Tags("Discovery");
        Summary("List regions");
        Description("Lists the regions and nodes in this TerraScale cluster with their status. No authentication.");
    }

    public override ValueTask<IReadOnlyList<RegionPeer>> HandleAsync(CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        return ValueTask.FromResult(LiveRegions.Snapshot(config, discovery));
    }
}
