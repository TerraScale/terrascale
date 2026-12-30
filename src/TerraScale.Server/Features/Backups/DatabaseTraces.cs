using TerraScale.Engine;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

internal static class DatabaseTraces
{
    public static bool SaysNeverUsed(DatabaseInfo database) =>
        database.Use is { } use
            ? string.Equals(use, DatabaseUse.Unused, StringComparison.Ordinal)
            : SchemaRolloutService.IsCatalogPending(database);

    public static async ValueTask<string?> FindAsync(
        DatabaseInfo database, BackupInfo? latest, BackupStore backups, TieredStorageService? tiering, CancellationToken cancellationToken)
    {
        if (latest is { LastSeq: > 0 } && latest.CreatedAt >= database.CreatedAt)
        {
            return $"backup {latest.Id} was made of it before";
        }

        if (string.Equals(database.Use, DatabaseUse.Used, StringComparison.Ordinal))
        {
            return "its record shows that it was used";
        }

        if (database is { Use: null, Tenant: { State: SystemStore.TenantReadyState, Template.Length: > 0 } })
        {
            return "its schema was put in place for a first write";
        }

        var databaseKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
        var restored = await backups.GetAuthoritativeEpochAsync(databaseKey, cancellationToken) switch
        {
            long epoch => epoch > 0 ? "it was restored from a backup before" : null,
            BackupStorageFailure failure => $"its restore record cannot be read: {failure.Message}",
        };
        if (restored is not null || tiering is null || database.Use is not null)
        {
            return restored;
        }

        return await tiering.GetStateAsync(databaseKey, cancellationToken) switch
        {
            DatabaseStorageState => "it has a storage tier record",
            TierStateMissing => null,
            TierStorageFailure failure => $"its storage tier record cannot be read: {failure.Message}",
        };
    }

    public static async ValueTask<DatabaseUnusedOutcome> CheckUnusedAsync(
        string databaseKey, SystemStore system, BackupStore backups, TieredStorageService tiering, CancellationToken cancellationToken)
    {
        if (!TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var databaseName))
        {
            return new DatabaseUnused(databaseKey);
        }

        var lookup = await system.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo database => await CheckRecordedAsync(databaseKey, database, backups, tiering, cancellationToken),
            SystemNotFound => new DatabaseUnused(databaseKey),
            SystemStorageError failure => new StorageFailure(failure.Message),
        };
    }

    private static async ValueTask<DatabaseUnusedOutcome> CheckRecordedAsync(
        string databaseKey, DatabaseInfo database, BackupStore backups, TieredStorageService tiering, CancellationToken cancellationToken)
    {
        var found = await backups.FindLatestCompletedAsync(database.ProjectId, database.Name, cancellationToken);
        if (found is BackupStorageFailure unread)
        {
            return new StorageFailure(unread.Message);
        }

        var latest = found switch
        {
            BackupInfo backup => backup,
            BackupNotFound => null,
            BackupStorageFailure => null,
        };
        return await FindAsync(database, latest, backups, tiering, cancellationToken) is { } trace
            ? new DatabaseDataMissing(databaseKey, trace)
            : new DatabaseUnused(databaseKey);
    }
}
