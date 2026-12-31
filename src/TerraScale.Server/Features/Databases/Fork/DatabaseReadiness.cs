namespace TerraScale.Server;

internal readonly record struct DatabaseReady;
internal readonly record struct DatabaseCopying;
internal readonly union DatabaseReadinessOutcome(DatabaseReady, DatabaseCopying);

internal static class DatabaseReadiness
{
    internal const string Code = "database_copying";
    internal const string Message = "The database copy is not ready. Check its status and try again.";

    internal static DatabaseReadinessOutcome Check(DatabaseInfo database) =>
        database.Fork is null or { State: "ready" } ? new DatabaseReady() : new DatabaseCopying();

    internal static bool IsReady(DatabaseInfo database) => Check(database) switch
    {
        DatabaseReady => true,
        DatabaseCopying => false,
    };

    internal static bool Blocks(HttpContext context, DatabaseInfo database) =>
        !IsReady(database) && !(HttpMethods.IsGet(context.Request.Method)
            && Infrastructure.ParsedDatabaseRouteFeature.GetOrParse(context) is { HasDatabase: true } route
            && route.AfterDatabase.Trim('/').IsEmpty);

    internal static IResult Conflict() => Infrastructure.RequestAuth.ErrorResult(409, Code, Message);
}
