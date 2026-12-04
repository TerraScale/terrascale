using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Health;

public sealed class HealthEndpoint(ServerConfig config) : EndpointWithoutRequest<HealthResponse>
{
    public override void Configure()
    {
        Get("/health");
        AllowAnonymous();
        Tags("Health");
    }

    public override ValueTask<HealthResponse> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new HealthResponse("ok", config.Region, config.Node));
}
