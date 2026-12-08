using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public readonly union MetricsSummaryResult(
    MetricsSummaryResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class GetMetricsSummaryEndpoint(RequestAuth auth, AnalyticsCluster? store = null)
    : Endpoint<MetricsSummaryRequest, MetricsSummaryResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/metrics/summary");
        Alias("/metrics/summary");
        AuthenticateInHandler();
        Tags("Analytics");
        Summary("Get metrics summary");
        Description("Returns request, error, latency and bandwidth totals for a project over range 1h, 24h, 7d or 30d. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<MetricsSummaryResult> HandleAsync(MetricsSummaryRequest request, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Analytics");
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var range = AnalyticsQuery.Normalize(request.Range);
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => DatabaseAccessResults.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess granted => await SummarizeAsync(store, granted.Project.Id, range, cancellationToken),
        };
    }

    private static async ValueTask<MetricsSummaryResult> SummarizeAsync(
        AnalyticsCluster store,
        string projectId,
        string? range,
        CancellationToken cancellationToken)
    {
        var outcome = await store.QuerySummaryAsync(projectId, range, cancellationToken);
        return outcome switch
        {
            MetricsSummaryResponse response => response,
            AnalyticsInvalidRange invalid => new ApiBadRequest(invalid.Message, "invalid_range"),
            AnalyticsStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
