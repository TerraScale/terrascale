using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public readonly union ProjectAnalyticsResult(
    ProjectAnalyticsResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed record AnalyticsQueryRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null,
    [property: Description("Limit analytics to one database by name.")] string? Database = null);

public sealed record MetricsSummaryRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null);

public sealed class GetProjectAnalyticsEndpoint(RequestAuth auth, AnalyticsCluster? store = null)
    : Endpoint<AnalyticsQueryRequest, ProjectAnalyticsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/analytics");
        Alias("/analytics");
        AuthenticateInHandler();
        Tags("Analytics");
        Summary("Get project analytics");
        Description("Returns request totals, a time series and a per-endpoint breakdown for range 1h, 24h, 7d or 30d, optionally for one database. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<ProjectAnalyticsResult> HandleAsync(AnalyticsQueryRequest request, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Analytics");
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var range = AnalyticsQuery.Normalize(request.Range);
        var database = AnalyticsQuery.Normalize(request.Database);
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
            AuthorizedProjectAccess granted => await QueryAsync(store, granted.Project.Id, range, database, cancellationToken),
        };
    }

    private static async ValueTask<ProjectAnalyticsResult> QueryAsync(
        AnalyticsCluster store,
        string projectId,
        string? range,
        string? database,
        CancellationToken cancellationToken)
    {
        if (database is not null && !Identifiers.IsValidName(database))
        {
            return new ApiBadRequest("database must match ^[a-z][a-z0-9_]{0,62}$.", "invalid_database");
        }

        var outcome = await store.QueryAnalyticsAsync(projectId, range, database, cancellationToken);
        return outcome switch
        {
            ProjectAnalyticsResponse response => response,
            AnalyticsInvalidRange invalid => new ApiBadRequest(invalid.Message, "invalid_range"),
            AnalyticsStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}

public static class AnalyticsQuery
{
    public const string RangeDescription = "Time window: 1h (default), 24h, 7d or 30d.";

    public static string? Normalize(string? value) => value is { Length: > 0 } ? value.Trim() : null;
}
