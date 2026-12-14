using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public sealed record ReadyResponse(string Status, string Region, string Node, bool Limited);

public sealed class ReadyEndpoint(ReadinessProbe probe) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Verbs(HttpMethods.Get, HttpMethods.Head);
        Route("/ready");
        AllowAnonymous();
        Tags("Health");
        Summary("Readiness check");
        Description("Returns 200 when the service can receive requests or 503 when temporarily unavailable.");
        Produces<ReadyResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        var result = await probe.CheckAsync(cancellationToken);
        return result switch
        {
            ReadyOk ok => Results.Json(
                new ReadyResponse("ready", ok.Region, string.Empty, ok.Degraded.Count > 0),
                ServerJson.Options,
                statusCode: StatusCodes.Status200OK),
            ReadyStopping => Unavailable(),
            ReadyInitialSync => Unavailable(),
            ReadyWarming => Unavailable(),
            ReadySystemUnavailable => Unavailable(),
            ReadyDiskLow => Unavailable(),
            ReadyIssuerConflict => Unavailable(),
        };
    }

    private IResult Unavailable()
    {
        HttpContext.Response.Headers[HeaderNames.RetryAfter] = "5";
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "service_unavailable", "The service is temporarily unavailable.");
    }
}
