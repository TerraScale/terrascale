using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CollectionVisibilityMiddleware(RequestDelegate next, DocumentEngine engine, DatabaseRouteAccess routeAccess, DatabaseCatchUp catchUp)
{
    private const string Marker = "/collections/";
    private const string BulkCreate = "bulk/create";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ParsedDatabaseRouteFeature.GetOrParse(context) is { HasSegmentAfterDatabase: true, ResolvedDatabase: { } database } route
            && CollectionOf(route) is { } collection
            && SystemStore.ResolveEngineKey(database.ProjectId, database.Name) is var databaseKey
            && !engine.HoldsCollection(databaseKey, collection)
            && engine.DatabaseExists(databaseKey)
                ? FindAsync(context, database, databaseKey, collection)
                : next(context);
    }

    private async Task FindAsync(HttpContext context, DatabaseInfo database, string databaseKey, string collection)
    {
        if (await routeAccess.DenialAsync(context, database.ProjectId, database.Name, database, context.RequestAborted) is null
            && await catchUp.FindCollectionAsync(databaseKey, collection, context.RequestAborted) is PeersUndecided undecided)
        {
            await DatabaseCatchUp.Refusal(context, undecided).ExecuteAsync(context);
            return;
        }

        await next(context);
    }

    private static string? CollectionOf(ParsedDatabaseRouteFeature route)
    {
        var rest = route.AfterDatabase;
        if (!rest.StartsWith(Marker, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        rest = rest[Marker.Length..];
        if (rest.TrimEnd('/').Equals(BulkCreate, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var end = rest.IndexOf('/');
        var name = end < 0 ? rest : rest[..end];
        return name.IsEmpty ? null : name.ToString();
    }
}
