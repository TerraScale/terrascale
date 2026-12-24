using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly union DatabaseFindOutcome(DatabaseInfo, SystemNotFound, SystemStorageError, PeersUndecided);

public readonly union CollectionFindOutcome(bool, PeersUndecided);

public sealed class DatabaseCatchUp(SystemStore systemStore, DocumentEngine engine, ReplicationCoordinator coordinator)
{
    public async ValueTask<DatabaseFindOutcome> FindDatabaseAsync(string projectId, string database, CancellationToken cancellationToken)
    {
        var known = await systemStore.GetDatabaseByNameAsync(projectId, database, cancellationToken);
        if (known is not SystemNotFound || !Identifiers.IsValidName(database) || !Identifiers.IsValidDocumentId(projectId))
        {
            return Widen(known);
        }

        var asked = await coordinator.CatchUpDatabaseRecordAsync(
            projectId,
            database,
            async token => await systemStore.GetDatabaseByNameAsync(projectId, database, token) is DatabaseInfo,
            cancellationToken);
        var found = await systemStore.GetDatabaseByNameAsync(projectId, database, cancellationToken);
        return asked is PeersUndecided undecided && found is SystemNotFound ? undecided : Widen(found);
    }

    public async ValueTask<CollectionFindOutcome> FindCollectionAsync(string databaseKey, string collection, CancellationToken cancellationToken)
    {
        if (await IsHereAsync(databaseKey, collection, cancellationToken))
        {
            return true;
        }

        if (!Identifiers.IsValidName(collection))
        {
            return false;
        }

        var asked = await coordinator.CatchUpDatabaseContentAsync(databaseKey, token => IsHereAsync(databaseKey, collection, token), cancellationToken);
        return await IsHereAsync(databaseKey, collection, cancellationToken)
            ? true
            : asked switch
            {
                PeersAsked => false,
                PeersUndecided undecided => undecided,
            };
    }

    public static IResult Refusal(HttpContext context, PeersUndecided undecided)
    {
        ArgumentNullException.ThrowIfNull(context);
        ReadCacheHeaders.ApplyNoStore(context.Response);
        context.Response.Headers.RetryAfter = "1";
        return RequestAuth.ErrorResult(
            StatusCodes.Status503ServiceUnavailable,
            ReplicationBookmarkMiddleware.CatchingUpCode,
            $"This server does not have what you asked for yet, and server {undecided.Node} did not answer in time whether it exists. Retry shortly.");
    }

    private async ValueTask<bool> IsHereAsync(string databaseKey, string collection, CancellationToken cancellationToken) =>
        engine.HoldsCollection(databaseKey, collection)
        || await engine.GetCollectionAsync(databaseKey, collection, cancellationToken) switch
        {
            CollectionDefinition => true,
            CollectionNotFound => false,
            StorageFailure => true,
        };

    private static DatabaseFindOutcome Widen(DatabaseLookupOutcome lookup) => lookup switch
    {
        DatabaseInfo found => found,
        SystemNotFound missing => missing,
        SystemStorageError error => error,
    };
}
