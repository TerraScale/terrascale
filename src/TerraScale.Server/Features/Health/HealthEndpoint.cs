using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Health;

public sealed class HealthEndpoint(ServerConfig config) : EndpointWithoutRequest<HealthResponse>
{
    public override void Configure()
    {
        Get("/health");
        AllowAnonymous();
        Tags("Health");
        Summary("Health check");
        Description("Liveness probe reporting status, region and node. No authentication.");
    }

    public override ValueTask<HealthResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return ValueTask.FromResult(new HealthResponse("ok", config.Region, config.Node));
    }
}
