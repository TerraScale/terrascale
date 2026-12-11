using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Discovery;

public sealed class DiscoveryEndpoint(DiscoverySnapshotCache cache) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/discovery");
        AllowAnonymous();
        Tags("Discovery");
        Summary("Get discovery document");
        Description("Describes this node: region, public URL, peer regions, endpoint templates, enabled capabilities and configuration warnings for partially configured optional integrations. No authentication.");
        Produces<DiscoveryDocument>();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(cache.GetDiscoveryResult());
}
