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
        Description("Lists public service endpoints, regions and supported features.");
        Produces<DiscoveryDocument>();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(cache.GetDiscoveryResult());
}
