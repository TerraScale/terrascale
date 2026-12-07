using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct AuthorizedDatabase(ProjectInfo Project, DatabaseInfo Database, string EngineKey);

public readonly union DatabaseAccessOutcome(AuthorizedDatabase, AccessDenied);

public sealed class DatabaseAccess(RequestAuth auth, SystemStore systemStore)
{
    public async ValueTask<DatabaseAccessOutcome> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var projectId = RouteValue(context, "projectId");
        var databaseName = RouteValue(context, "database");
        var projectAccess = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        DatabaseAccessOutcome access = projectAccess switch
        {
            AccessDenied denied => denied,
            AuthorizedProjectAccess ok => await ResolveDatabaseAsync(context, ok.Project, databaseName, cancellationToken),
        };
        return access switch
        {
            AuthorizedDatabase granted => Stamp(context, granted),
            AccessDenied denied => denied,
        };
    }

    private static AuthorizedDatabase Stamp(HttpContext context, AuthorizedDatabase granted)
    {
        RequestAuth.MarkAuthorizedDatabase(context, granted.Database.Name);
        return granted;
    }

    public static string RouteValue(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var val) && val?.ToString() is { } text ? text : string.Empty;

    private async ValueTask<DatabaseAccessOutcome> ResolveDatabaseAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsSystemDatabase(project.Id, databaseName))
        {
            var caller = await auth.ResolveCallerAsync(context, cancellationToken);
            if (caller is not AuthenticatedUser user || !string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal))
            {
                return new AccessDenied(
                    StatusCodes.Status403Forbidden,
                    new ApiError("platform_owner_only", "Only the signed-in platform owner can access the internal system database."));
            }
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo db => new AuthorizedDatabase(project, db, SystemStore.ResolveEngineKey(project.Id, db.Name)),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("database_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }
}
