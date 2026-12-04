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
                $"{config.PublicUrl}/oauth",
                $"{config.PublicUrl}/.well-known/openid-configuration",
                $"{config.PublicUrl}/.well-known/jwks.json",
                $"{config.PublicUrl}/projects",
                $"{config.PublicUrl}/billing",
                $"{config.PublicUrl}/discovery",
                $"{config.PublicUrl}/regions",
                $"{config.PublicUrl}/api/docs",
                $"{config.PublicUrl}/openapi/terrascale.json")));
}
