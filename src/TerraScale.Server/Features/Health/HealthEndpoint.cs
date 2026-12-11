using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public sealed class HealthEndpoint(ServerConfig config) : EndpointWithoutRequest<HealthResponse>
{
    public override void Configure()
    {
        Verbs(HttpMethods.Get, HttpMethods.Head);
        Route("/health");
        AllowAnonymous();
        Tags("Health");
        Summary("Health check");
        Description("Liveness probe reporting status, region and node. No authentication.");
    }

    public override ValueTask<HealthResponse> HandleAsync(CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        return ValueTask.FromResult(new HealthResponse("ok", config.Region, config.Node));
    }
}
