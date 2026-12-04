using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public sealed class ReadyEndpoint(ServerConfig config, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/ready");
        AllowAnonymous();
        Tags("Health");
        Produces<HealthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await engine.ListCollectionsAsync(SystemStore.SystemDb, cancellationToken);
        return outcome switch
        {
            IReadOnlyList<CollectionDefinition> => Results.Json(
                new HealthResponse("ready", config.Region, config.Node),
                ServerJsonContext.Default.HealthResponse,
                statusCode: StatusCodes.Status200OK),
            StorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", failure.Detail),
        };
    }
}
