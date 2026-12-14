using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel(TimeProvider timeProvider)
{
    private bool? backupsEnabled;

    private IReadOnlyList<string>? regions;

    public async ValueTask<DatabasesModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        string requestedDatabase,
        string requestedCollection,
        string requestedRange,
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
        var (known, knownRegions) = backupsEnabled is not null && regions is not null
            ? (backupsEnabled, regions)
            : await DiscoveryAsync(sdk, cancellationToken);
        return await listedTask switch
        {
            IReadOnlyList<DatabaseInfo> databases => databases.Any(d => string.Equals(d.Name, requestedDatabase, StringComparison.Ordinal))
                ? new DatabasesModel(projectId, databases, await DetailAsync(sdk, projectId, requestedDatabase, requestedCollection, DatabasesRoutes.RangeOf(requestedRange), cancellationToken), actionError, now, trigger, known, knownRegions)
                : new DatabasesModel(projectId, databases, null, actionError, now, trigger, known, knownRegions) { Cards = await CardsAsync(sdk, projectId, databases, cancellationToken) },
            ApiFailure failure => new DatabasesModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger, known, knownRegions),
        };
    }

    private static async Task<IReadOnlyList<DatabaseCard>> CardsAsync(
        TerraScaleClient sdk,
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        CancellationToken cancellationToken)
    {
        var cards = new DatabaseCard[databases.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, databases.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                var info = databases[index];
                var storageTask = sdk.Database(projectId, info.Name).GetStorageAsync(ct);
                var analyticsTask = sdk.Analytics.GetAnalyticsAsync(projectId, AnalyticsRange.LastDay, info.Name, ct);
                var storage = await storageTask switch
                {
                    DatabaseStorageStatus status => status,
                    ApiFailure => null,
                };
                var analytics = await analyticsTask switch
                {
                    ProjectAnalytics result => result,
                    ApiFailure => null,
                };
                cards[index] = new DatabaseCard(info, storage, analytics);
            });
        return cards;
    }

    private async ValueTask<(bool? BackupsEnabled, IReadOnlyList<string> Regions)> DiscoveryAsync(TerraScaleClient sdk, CancellationToken cancellationToken)
    {
        var result = await sdk.Discovery.GetDiscoveryAsync(cancellationToken) switch
        {
            DiscoveryResponse discovery => (discovery.Capabilities?.Backups.Enabled, discovery.Regions.Select(static peer => peer.Region).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
            ApiFailure => ((bool?)null, (IReadOnlyList<string>)[]),
        };
        backupsEnabled = result.Item1;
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
                "Moved to cold storage",
                $"{result.DatabaseName} is now {result.Tier}: {DashboardFormat.Bytes(result.RawBytes)} raw → {DashboardFormat.Bytes(result.CompressedBytes)} compressed."),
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
                result.Hydrated ? "Returned to active storage" : "Already hot",
                result.Hydrated
                    ? $"{result.DatabaseName} is {result.Tier} again: {DashboardFormat.Bytes(result.RawBytes)} restored."
                    : $"{result.DatabaseName} was already active."),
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
                $"{DashboardFormat.Bytes(backup.CompressedBytes)} snapshot ({backup.Id}).",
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
                $"{result.DatabaseName} was restored from the selected backup."),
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

    private static async Task<DatabaseDetail> DetailAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string requestedCollection,
        string range,
        CancellationToken cancellationToken)
    {
        var db = sdk.Database(projectId, database);
        var backupsTask = db.GetBackupListAsync(cancellationToken);
        var analyticsTask = sdk.Analytics.GetAnalyticsAsync(projectId, new AnalyticsRange(range), database, cancellationToken);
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
        var (analytics, analyticsError) = AnalyticsOf(await analyticsTask);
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
            collections.FirstOrDefault(c => string.Equals(c.Name, selected, StringComparison.Ordinal)))
        {
            Range = range,
            Analytics = analytics,
            AnalyticsError = analyticsError,
        };
    }

    private static (ProjectAnalytics? Analytics, DashboardError? Error) AnalyticsOf(GetAnalyticsOutcome outcome) => outcome switch
    {
        ProjectAnalytics result => (result, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<CollectionDefinition> Items, DashboardError? Error) CollectionsOf(ListCollectionsOutcome outcome) => outcome switch
    {
        IReadOnlyList<CollectionDefinition> items => (items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
