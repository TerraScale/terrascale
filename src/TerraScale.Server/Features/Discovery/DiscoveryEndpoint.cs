using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Discovery;

public sealed class DiscoveryEndpoint(ServerConfig config) : EndpointWithoutRequest<DiscoveryResponse>
{
    public override void Configure()
    {
        Get("/discovery");
        AllowAnonymous();
        Tags("Discovery");
    }

    public override ValueTask<DiscoveryResponse> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new DiscoveryResponse(
            "terrascale",
            config.Region,
            config.Node,
            config.PublicUrl,
            config.Regions,
            new DiscoveryEndpoints(
                $"{config.PublicUrl}/auth",
                $"{config.PublicUrl}/projects",
                $"{config.PublicUrl}/discovery",
                $"{config.PublicUrl}/docs",
                config.PublicUrl)));
}
