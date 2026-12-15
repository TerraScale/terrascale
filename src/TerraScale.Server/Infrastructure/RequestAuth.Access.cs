namespace TerraScale.Server.Infrastructure;

public sealed partial class RequestAuth
{
    private const string AccessItem = "ts.auth.access";

    private sealed record CachedAccess(string ProjectId, ProjectAccessOutcome Outcome);

    public ValueTask<ProjectAccessOutcome> DecideProjectAccessAsync(
        HttpContext context,
        string? projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = projectId ?? string.Empty;
        var route = context.Features.Get<ParsedDatabaseRouteFeature>();
        if (route is not null)
        {
            if (route.TryGetProjectAccess(key, out var routeHit))
            {
                return ValueTask.FromResult(routeHit);
            }
        }
        else if (context.Items.TryGetValue(AccessItem, out var cached)
            && cached is CachedAccess hit
            && string.Equals(hit.ProjectId, key, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(hit.Outcome);
        }

        var evalTask = EvaluateProjectAccessAsync(context, key, cancellationToken);
        if (evalTask.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(CacheProjectAccess(context, route, key, evalTask.Result));
        }

        return DecideProjectAccessSlowAsync(context, route, key, evalTask);
    }

    private static async ValueTask<ProjectAccessOutcome> DecideProjectAccessSlowAsync(
        HttpContext context,
        ParsedDatabaseRouteFeature? route,
        string key,
        ValueTask<ProjectAccessOutcome> pending) =>
        CacheProjectAccess(context, route, key, await pending);

    private static ProjectAccessOutcome CacheProjectAccess(
        HttpContext context,
        ParsedDatabaseRouteFeature? route,
        string key,
        ProjectAccessOutcome outcome)
    {
        var settled = outcome switch
        {
            AuthorizedProjectAccess => true,
            AccessDenied denied => denied.StatusCode < StatusCodes.Status500InternalServerError,
        };
        if (settled)
        {
            if (route is not null)
            {
                route.SetProjectAccess(key, outcome);
            }
            else
            {
                context.Items[AccessItem] = new CachedAccess(key, outcome);
            }
        }

        return outcome;
    }
}
