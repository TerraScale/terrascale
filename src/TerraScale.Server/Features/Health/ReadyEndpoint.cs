using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public sealed record ReadyResponse(string Status, string Region, string Node, bool Limited, int StalledDatabases);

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
            ReadyOk ok => OkResult(ok),
            ReadyStopping => Unavailable(),
            ReadyInitialSync => Unavailable(),
            ReadyWarming => Unavailable(),
            ReadySystemUnavailable => Unavailable(),
            ReadyDiskLow => Unavailable(),
            ReadyIssuerConflict => Unavailable(),
            ReadyRetiring => Unavailable(RetiringCode, "This node is retiring and hands its data off to its peers; send requests to another node."),
        };
    }

    public const string RetiringCode = "retiring";

    public const string PublicGuardHeader = "X-TS-Public-Guard";

    private IResult OkResult(ReadyOk ok)
    {
        HttpContext.Response.Headers[PublicGuardHeader] = "1";
        return Results.Json(
            new ReadyResponse("ready", ok.Region, string.Empty, ok.Degraded.Count > 0, ok.StalledDatabases),
            ServerJson.Options,
            statusCode: StatusCodes.Status200OK);
    }

    private IResult Unavailable(string code = "service_unavailable", string message = "The service is temporarily unavailable.")
    {
        HttpContext.Response.Headers[HeaderNames.RetryAfter] = "5";
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message);
    }
}
