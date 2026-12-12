using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel(TimeProvider timeProvider)
{
    private DiscoveryCapabilities? capabilities;

    private IReadOnlyList<RegionPeer>? regions;

    public async ValueTask<DatabasesModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        string requestedDatabase,
        string requestedCollection,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(projectId);
        ArgumentNullException.ThrowIfNull(requestedDatabase);
        ArgumentNullException.ThrowIfNull(requestedCollection);
        var now = timeProvider.GetUtcNow();
        if (projectId.Length == 0)
        {
            return new DatabasesModel(projectId, [], null, actionError, now, trigger, null, regions);
        }

        var listedTask = PagedListing.DatabasesAsync(sdk, projectId, cancellationToken);
        var (known, knownRegions) = capabilities is not null && regions is not null
            ? (capabilities, regions)
            : await DiscoveryAsync(sdk, cancellationToken);
        return await listedTask switch
        {
            IReadOnlyList<DatabaseInfo> databases => new DatabasesModel(
                projectId,
                databases,
                await DetailAsync(sdk, projectId, DashboardSelection.RequestedOrFirst(databases, requestedDatabase, static d => d.Name), requestedCollection, cancellationToken),
                actionError,
                now,
                trigger,
                known,
                knownRegions),
            ApiFailure failure => new DatabasesModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger, known, knownRegions),
        };
    }

    private async ValueTask<(DiscoveryCapabilities? Capabilities, IReadOnlyList<RegionPeer> Regions)> DiscoveryAsync(TerraScaleClient sdk, CancellationToken cancellationToken)
    {
        var result = await sdk.Discovery.GetDiscoveryAsync(cancellationToken) switch
        {
            DiscoveryResponse discovery => (discovery.Capabilities, discovery.Regions),
            ApiFailure => ((DiscoveryCapabilities?)null, (IReadOnlyList<RegionPeer>)[]),
        };
        capabilities = result.Item1;
        regions = result.Item2;
        return result;
    }

    public static async ValueTask<DatabaseCommandOutcome> CreateAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateDatabaseInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!SchemaForms.IsName(input.Name))
        {
            return new DatabaseValidationFailed("Database names start with a lowercase letter and use a-z, 0-9 or _.");
        }

        if (input.RegionsSpecified && (input.Regions is null || input.Regions.Count == 0))
        {
            return new DatabaseValidationFailed("Select at least one region for the database.");
        }

        var outcome = input.Regions is { Count: > 0 } selectedRegions
            ? await sdk.Projects.CreateDatabaseAsync(projectId, input.Name, selectedRegions, cancellationToken)
            : await sdk.Projects.CreateDatabaseAsync(projectId, input.Name, cancellationToken);
        return outcome switch
        {
            DatabaseInfo database => new DatabaseRedirected(DatabasesRoutes.SelectUrl(projectId, database.Name)),
            ApiFailure failure => new DatabaseApiFailed(input.SelectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        if (database.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a database to delete.");
        }

        return await sdk.Projects.DeleteDatabaseAsync(projectId, database, cancellationToken) switch
        {
            DeletedResponse => new DatabaseMutated(string.Empty, "Database deleted", $"{database} and its collections were removed."),
            ApiFailure failure => new DatabaseApiFailed(database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> EvictAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        if (database.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a database to evict.");
        }

        return await sdk.Database(projectId, database).EvictAsync(cancellationToken) switch
        {
            EvictDatabaseResponse result => new DatabaseMutated(
                database,
                "Evicted to S3",
                $"{result.DatabaseName} is now {result.Tier}: {DashboardFormat.Bytes(result.RawBytes)} raw → {DashboardFormat.Bytes(result.CompressedBytes)} zstd."),
            ApiFailure failure => new DatabaseApiFailed(database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> HydrateAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        if (database.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a database to hydrate.");
        }

        return await sdk.Database(projectId, database).HydrateAsync(cancellationToken) switch
        {
            HydrateDatabaseResponse result => new DatabaseMutated(
                database,
                result.Hydrated ? "Hydrated from S3" : "Already hot",
                result.Hydrated
                    ? $"{result.DatabaseName} is {result.Tier} again: {DashboardFormat.Bytes(result.RawBytes)} restored to local disk."
                    : $"{result.DatabaseName} was already on local disk."),
            ApiFailure failure => new DatabaseApiFailed(database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> CreateBackupAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateBackupInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Database.Length == 0 || input.Label.Length > 120)
        {
            return new DatabaseValidationFailed("Choose a database and keep the label under 120 characters.");
        }

        return await sdk.Database(projectId, input.Database).CreateBackupAsync(input.Label.Length > 0 ? input.Label : null, cancellationToken) switch
        {
            BackupInfo backup => new DatabaseMutated(
                input.Database,
                "Backup created",
                $"Saved '{backup.DatabaseName}' at sequence {backup.LastSeq} in backup {backup.Id} ({DashboardFormat.Bytes(backup.CompressedBytes)}).",
                DatabasesRoutes.BackupFormId),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> RestoreBackupAsync(
        TerraScaleClient sdk,
        string projectId,
        BackupTargetInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Database.Length == 0 || input.BackupId.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a backup to restore.");
        }

        return await sdk.Database(projectId, input.Database).RestoreBackupAsync(input.BackupId, cancellationToken) switch
        {
            RestoreBackupResponse result => new DatabaseMutated(
                input.Database,
                "Backup restored",
                $"Restored '{result.DatabaseName}' from backup {result.BackupId} at sequence {result.LastSeq} (epoch {result.RestoreEpoch})."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DeleteBackupAsync(
        TerraScaleClient sdk,
        string projectId,
        BackupTargetInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Database.Length == 0 || input.BackupId.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a backup to delete.");
        }

        return await sdk.Database(projectId, input.Database).DeleteBackupAsync(input.BackupId, cancellationToken) switch
        {
            BackupDeletedResponse => new DatabaseMutated(input.Database, "Backup deleted", $"Removed backup {input.BackupId} of '{input.Database}'."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    private static async Task<DatabaseDetail?> DetailAsync(
        TerraScaleClient sdk,
        string projectId,
        string? database,
        string requestedCollection,
        CancellationToken cancellationToken)
    {
        if (database is null)
        {
            return null;
        }

        var db = sdk.Database(projectId, database);
        var backupsTask = db.GetBackupListAsync(cancellationToken);
        var probe = await DatabaseTiers.ProbeAsync(db, cancellationToken);
        var (storage, storageError, cold) = probe switch
        {
            DatabaseBrowsable hot => (hot.Storage, (DashboardError?)null, false),
            DatabaseCold evicted => (evicted.Storage, (DashboardError?)null, true),
            DatabaseTierUnknown unknown => ((DatabaseStorageStatus?)null, unknown.Error, false),
        };
        var (collections, collectionsError) = probe switch
        {
            DatabaseBrowsable => CollectionsOf(await db.ListCollectionsAsync(cancellationToken)),
            DatabaseCold => ((IReadOnlyList<CollectionDefinition>)[], (DashboardError?)null),
            DatabaseTierUnknown unknown => ((IReadOnlyList<CollectionDefinition>)[], DatabaseTiers.Hidden(unknown.Error)),
        };
        var backupsOutcome = await backupsTask;
        var (backups, schedule, backupsError) = backupsOutcome switch
        {
            BackupList list => (list.Items, list.Schedule, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<BackupInfo>)[], (BackupSchedule?)null, DashboardErrorMapper.Map(failure)),
        };
        var selected = DashboardSelection.RequestedOrFirst(collections, requestedCollection, static c => c.Name);
        return new DatabaseDetail(
            database,
            storage,
            storageError,
            cold,
            collections,
            collectionsError,
            backups,
            schedule,
            backupsError,
            collections.FirstOrDefault(c => string.Equals(c.Name, selected, StringComparison.Ordinal)));
    }

    private static (IReadOnlyList<CollectionDefinition> Items, DashboardError? Error) CollectionsOf(ListCollectionsOutcome outcome) => outcome switch
    {
        IReadOnlyList<CollectionDefinition> items => (items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
