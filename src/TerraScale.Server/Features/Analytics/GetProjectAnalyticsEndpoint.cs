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

public sealed class GetProjectAnalyticsEndpoint(RequestAuth auth, AnalyticsStore? store = null)
    : EndpointWithoutRequest<ProjectAnalyticsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/analytics");
        AuthenticateInHandler();
        Tags("Analytics");
    }

    public override async ValueTask<ProjectAnalyticsResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Analytics");
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var range = AnalyticsQuery.Read(HttpContext, "range");
        var database = AnalyticsQuery.Read(HttpContext, "database");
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
        AnalyticsStore store,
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
    public static string? Read(HttpContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Query.TryGetValue(name, out var values) && values.ToString() is { Length: > 0 } value
            ? value.Trim()
            : null;
    }
}
