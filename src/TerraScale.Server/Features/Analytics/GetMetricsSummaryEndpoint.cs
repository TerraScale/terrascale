using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed class GetMetricsSummaryEndpoint(RequestAuth auth, AnalyticsCluster? store = null)
    : Endpoint<MetricsSummaryRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/metrics/summary");
        Alias("/metrics/summary");
        AuthenticateInHandler();
        Tags("Analytics");
        Summary("Get metrics summary");
        Description("Returns request, error, latency and bandwidth totals for a project over range 1h, 24h, 7d or 30d. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<MetricsSummaryResponse>(StatusCodes.Status200OK);
        Produces<ApiErrorBody>(StatusCodes.Status400BadRequest);
        Produces<ApiErrorBody>(StatusCodes.Status401Unauthorized);
        Produces<ApiErrorBody>(StatusCodes.Status403Forbidden);
        Produces<ApiErrorBody>(StatusCodes.Status404NotFound);
        Produces<ApiErrorBody>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiErrorBody>(StatusCodes.Status500InternalServerError);
    }

    public override ValueTask<IResult> HandleAsync(MetricsSummaryRequest request, CancellationToken cancellationToken) =>
        AnalyticsQuery.HandleAsync(HttpContext, auth, store, request.Range, null, summary: true, cancellationToken);
}
