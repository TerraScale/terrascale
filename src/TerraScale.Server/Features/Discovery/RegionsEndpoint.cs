using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Discovery;

public sealed class RegionsEndpoint(ServerConfig config) : EndpointWithoutRequest<IReadOnlyList<RegionPeer>>
{
    public override void Configure()
    {
        Get("/regions");
        AllowAnonymous();
        Tags("Discovery");
    }

    public override ValueTask<IReadOnlyList<RegionPeer>> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(config.Regions);
}
