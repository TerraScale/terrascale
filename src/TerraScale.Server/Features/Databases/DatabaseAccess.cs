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
        return projectAccess switch
        {
            AccessDenied denied => denied,
            AuthorizedProjectAccess ok => await ResolveDatabaseAsync(ok.Project, databaseName, cancellationToken),
        };
    }

    public static string RouteValue(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var val) && val?.ToString() is { } text ? text : string.Empty;

    private async ValueTask<DatabaseAccessOutcome> ResolveDatabaseAsync(
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo db => new AuthorizedDatabase(project, db, SystemStore.ProjectDbKey(project.Id, db.Name)),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("database_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }
}
