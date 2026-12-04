using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Health;

public sealed class ReadyEndpoint(ServerConfig config) : EndpointWithoutRequest<HealthResponse>
{
    public override void Configure()
    {
        Get("/ready");
        AllowAnonymous();
        Tags("Health");
    }

    public override ValueTask<HealthResponse> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new HealthResponse("ready", config.Region, config.Node));
}
