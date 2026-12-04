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

public sealed class GetMetricsSummaryEndpoint(RequestAuth auth, AnalyticsStore? store = null)
    : EndpointWithoutRequest<MetricsSummaryResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/metrics/summary");
        AuthenticateInHandler();
        Tags("Analytics");
    }

    public override async ValueTask<MetricsSummaryResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Analytics");
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var range = AnalyticsQuery.Read(HttpContext, "range");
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
        AnalyticsStore store,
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
