using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public sealed record ReadyResponse(string Status, string Region, string Node, IReadOnlyList<ReadyDegradation>? Degraded = null);

public sealed class ReadyEndpoint(ReadinessProbe probe) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Verbs(HttpMethods.Get, HttpMethods.Head);
        Route("/ready");
        AllowAnonymous();
        Tags("Health");
        Summary("Readiness check");
        Description("Returns 200 when this node can serve traffic and 503 during initial replication sync or shutdown, when the system store is unreadable or unwritable, when the data volume is low on space, or when the OIDC issuer conflicts with another node. Outages that disable only some features, such as object storage, keep the node ready and are listed under degraded. No authentication.");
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
                new ReadyResponse("ready", ok.Region, ok.Node, ok.Degraded.Count == 0 ? null : ok.Degraded),
                ServerJson.Options,
                statusCode: StatusCodes.Status200OK),
            ReadyStopping => Unavailable("shutting_down", "The node is shutting down."),
            ReadyInitialSync => Unavailable("replication_initial_sync", "Initial replication sync is still in progress."),
            ReadySystemUnavailable system => Unavailable(system.Reason, "The system store is unavailable."),
            ReadyDiskLow => Unavailable("disk_low", "The data volume is low on free space."),
            ReadyIssuerConflict => Unavailable("oidc_issuer_conflict", "This node's OIDC issuer differs from one declared earlier by another live node; set TS_OIDC_ISSUER to the same value on every node."),
        };
    }

    private IResult Unavailable(string code, string message)
    {
        HttpContext.Response.Headers[HeaderNames.RetryAfter] = "5";
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message);
    }
}
