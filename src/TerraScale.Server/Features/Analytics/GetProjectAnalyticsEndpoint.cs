using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed record AnalyticsQueryRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null,
    [property: Description("Limit analytics to one database by name.")] string? Database = null);

public sealed record MetricsSummaryRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null);

public sealed class GetProjectAnalyticsEndpoint(RequestAuth auth, AnalyticsCluster? store = null)
    : Endpoint<AnalyticsQueryRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/analytics");
        Alias("/analytics");
        AuthenticateInHandler();
        Tags("Analytics");
        Summary("Get project analytics");
        Description("Returns request totals, a time series and a per-endpoint breakdown for range 1h, 24h, 7d or 30d, optionally for one database. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ProjectAnalyticsResponse>(StatusCodes.Status200OK);
        Produces<ApiErrorBody>(StatusCodes.Status400BadRequest);
        Produces<ApiErrorBody>(StatusCodes.Status401Unauthorized);
        Produces<ApiErrorBody>(StatusCodes.Status403Forbidden);
        Produces<ApiErrorBody>(StatusCodes.Status404NotFound);
        Produces<ApiErrorBody>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiErrorBody>(StatusCodes.Status500InternalServerError);
    }

    public override ValueTask<IResult> HandleAsync(AnalyticsQueryRequest request, CancellationToken cancellationToken) =>
        AnalyticsQuery.HandleAsync(HttpContext, auth, store, request.Range, request.Database, summary: false, cancellationToken);
}

public static class AnalyticsQuery
{
    public const string RangeDescription = "Time window: 1h (default), 24h, 7d or 30d.";

    public static string? Normalize(string? value) => value is { Length: > 0 } ? value.Trim() : null;

    public static async ValueTask<IResult> HandleAsync(
        HttpContext context,
        RequestAuth auth,
        AnalyticsCluster? store,
        string? range,
        string? database,
        bool summary,
        CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Analytics");
        }

        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => DatabaseAccessResults.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess granted => await QueryAsync(store, granted.Project.Id, Normalize(range), Normalize(database), summary, cancellationToken),
        };
    }

    private static async ValueTask<IResult> QueryAsync(
        AnalyticsCluster store,
        string projectId,
        string? range,
        string? database,
        bool summary,
        CancellationToken cancellationToken)
    {
        if (database is not null && !Identifiers.IsValidName(database))
        {
            return new ApiBadRequest("database must match ^[a-z][a-z0-9_]{0,62}$.", "invalid_database");
        }

        var outcome = await store.QueryAsync(projectId, range, database, summary, cancellationToken);
        return outcome switch
        {
            CachedAnalyticsJson cached => cached,
            AnalyticsInvalidRange invalid => new ApiBadRequest(invalid.Message, "invalid_range"),
            AnalyticsStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
