using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Discovery;

public sealed class DiscoveryEndpoint(ServerConfig config, PeerDiscovery discovery, IServiceProvider services) : EndpointWithoutRequest<DiscoveryDocument>
{
    public override void Configure()
    {
        Get("/discovery");
        AllowAnonymous();
        Tags("Discovery");
        Summary("Get discovery document");
        Description("Describes this node: region, public URL, peer regions, endpoint templates, enabled capabilities and configuration warnings for partially configured optional integrations. No authentication.");
    }

    public override ValueTask<DiscoveryDocument> HandleAsync(CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        return ValueTask.FromResult(new DiscoveryDocument(
            "terrascale",
            config.Region,
            config.Node,
            config.PublicUrl,
            LiveRegions.Snapshot(config, discovery),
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
                $"{config.PublicUrl}/openapi/terrascale.json"),
            CapabilityReport.Build(config, services),
            CapabilityReport.Warnings(config)));
    }
}
