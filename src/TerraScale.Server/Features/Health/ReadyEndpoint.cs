using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public sealed class ReadyEndpoint(ReadinessProbe probe) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/ready");
        AllowAnonymous();
        Tags("Health");
        Summary("Readiness check");
        Description("Readiness probe; returns 200 when this node can serve traffic and 503 otherwise. No authentication.");
        Produces<HealthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        var result = await probe.CheckAsync(cancellationToken);
        return result switch
        {
            ReadyOk ok => Results.Json(new HealthResponse("ready", ok.Region, ok.Node), ServerJson.Options, statusCode: StatusCodes.Status200OK),
            ReadyStopping => Unavailable("shutting_down", "The node is shutting down."),
            ReadySystemUnavailable system => Unavailable(system.Reason, "The system store is unavailable."),
            ReadyDiskLow => Unavailable("disk_low", "The data volume is low on free space."),
            ReadyObjectStorageUnavailable => Unavailable("object_storage_unavailable", "Object storage is unreachable."),
        };
    }

    private IResult Unavailable(string code, string message)
    {
        HttpContext.Response.Headers[HeaderNames.RetryAfter] = "5";
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message);
    }
}
