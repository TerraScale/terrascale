using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel(TimeProvider timeProvider, DashboardOptions options)
{
    private sealed record CachedDiscovery(bool? BackupsEnabled, IReadOnlyList<string> Regions);

    private CachedDiscovery? cachedDiscovery;

    public async ValueTask<DatabasesModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        WorkspaceView view,
        DatabasesQuery query,
        bool interactive,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(projectId);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(query);
        var now = timeProvider.GetUtcNow();
        var cached = Volatile.Read(ref cachedDiscovery);
        if (projectId.Length == 0)
        {
            return new DatabasesModel(projectId, query, new StandardListing(new DirectoryPage([], null, null, null)), actionError, now, trigger, null, cached?.Regions)
            {
                IsPlatform = string.Equals(projectId, options.PlatformProjectId, StringComparison.Ordinal),
            };
        }

        Task<CachedDiscovery> discoveryTask = cached is not null
            ? Task.FromResult(cached)
            : DiscoveryAsync(sdk, cancellationToken).AsTask();
        var tenancyTask = TenancyAsync(sdk, projectId, cancellationToken);
        var capacityTask = CapacityAsync(sdk, projectId, cancellationToken);
        var roleTask = RoleAsync(sdk, projectId, cancellationToken);
        DirectoryPreferences preferences;
        DirectoryResolution resolution;
        if (query.IsBare)
        {
            using var speculativeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var preferencesTask = PreferencesAsync(sdk, projectId, cancellationToken);
            var speculativeTask = ResolveAsync(sdk, projectId, view, query, interactive, now, speculativeCts.Token);
            preferences = await preferencesTask;
            var effective = ApplyDefault(query, preferences.DefaultView);
            if (Same(query, effective))
            {
                resolution = await speculativeTask;
            }
            else
            {
                await speculativeCts.CancelAsync();
                await ((Task)speculativeTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                resolution = await ResolveAsync(sdk, projectId, view, effective, interactive, now, cancellationToken);
            }
        }
        else
        {
            var preferencesTask = PreferencesAsync(sdk, projectId, cancellationToken);
            var resolutionTask = ResolveAsync(sdk, projectId, view, query, interactive, now, cancellationToken);
            await Task.WhenAll(preferencesTask, resolutionTask);
            preferences = await preferencesTask;
            resolution = await resolutionTask;
        }
        var discovery = await discoveryTask;
        var final = resolution.Effective;
        return new DatabasesModel(
            projectId,
            final,
            resolution.Content,
            actionError ?? resolution.Error,
            now,
            trigger,
            discovery.BackupsEnabled,
            discovery.Regions)
        {
            Tenancy = await tenancyTask,
            Capacity = await capacityTask,
            Role = await roleTask,
            Preferences = resolution.Preferences is { } updated ? preferences with { State = updated } : preferences,
            Notice = trigger is not null && resolution.Notice == StaleDatabase ? DeletedDatabase(query.Database) : resolution.Notice,
            IsPlatform = string.Equals(projectId, options.PlatformProjectId, StringComparison.Ordinal),
            Canonical = Same(query, final) ? null : final,
        };
    }

    private static async Task<string?> RoleAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await sdk.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => project.Role,
            ApiFailure => null,
        };

    private static bool Same(DatabasesQuery requested, DatabasesQuery final) =>
        string.Equals(requested.View, final.View, StringComparison.Ordinal)
        && requested.ExplicitView == final.ExplicitView
        && string.Equals(requested.Tenant, final.Tenant, StringComparison.Ordinal)
        && string.Equals(requested.Database, final.Database, StringComparison.Ordinal)
        && string.Equals(requested.Search, final.Search, StringComparison.Ordinal)
        && string.Equals(requested.Cursor, final.Cursor, StringComparison.Ordinal)
        && string.Equals(requested.Collection, final.Collection, StringComparison.Ordinal)
        && string.Equals(requested.Range, final.Range, StringComparison.Ordinal)
        && requested.Overview == final.Overview;

    private async ValueTask<CachedDiscovery> DiscoveryAsync(TerraScaleClient sdk, CancellationToken cancellationToken)
    {
        var result = await sdk.Discovery.GetDiscoveryAsync(cancellationToken) switch
        {
            DiscoveryResponse discovery => new CachedDiscovery(
                discovery.Capabilities?.Backups.Enabled,
                discovery.Regions.Select(static peer => peer.Region).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
            ApiFailure => new CachedDiscovery(null, []),
        };
        if (result.BackupsEnabled is not null || result.Regions.Count > 0)
        {
            Volatile.Write(ref cachedDiscovery, result);
        }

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

        var outcome = await sdk.Projects.CreateDatabaseAsync(
            projectId,
            new CreateDatabaseRequest(input.Name)
            {
                Regions = input.Regions is { Count: > 0 } selected ? selected : null,
                Consistency = input.Consistency is DatabaseConsistency.Regional or DatabaseConsistency.Strong ? input.Consistency : null,
            },
            cancellationToken);
        return outcome switch
        {
            DatabaseInfo database => new DatabaseRedirected(DatabasesRoutes.SelectUrl(projectId, database.Name)),
            ApiFailure failure when IsDuplicateName(failure) => new DatabaseValidationFailed(
                $"A database named {input.Name.Trim()} already exists in this project. Choose a different name."),
            ApiFailure failure => new DatabaseApiFailed(input.SelectedDatabase, failure),
        };
    }

    internal static string? TypedNameRefusal(string expected, string typed, string missing, string unchanged) =>
        typed.Length == 0 ? missing
        : string.Equals(expected, typed, StringComparison.Ordinal) ? null
        : $"The name you typed does not match '{expected}'. {unchanged}";

    private static bool IsDuplicateName(ApiFailure failure) =>
        failure is Conflict { Code: ApiErrorCodes.Conflict or ApiErrorCodes.UniqueViolation } conflict &&
        conflict.Message.EndsWith("already exists in project.", StringComparison.Ordinal);

    public static async ValueTask<DatabaseCommandOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string confirmName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(confirmName);
        if (database.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a database to delete.");
        }

        if (TypedNameRefusal(database, confirmName, "Type the database name to confirm the deletion.", "Nothing was deleted.") is { } refused)
        {
            return new DatabaseValidationFailed(refused);
        }

        return await sdk.Projects.DeleteDatabaseAsync(projectId, database, cancellationToken) switch
        {
            DeletedResponse => new DatabaseMutated(string.Empty, "Database deleted", $"{database} and its collections were removed."),
            ApiFailure failure => new DatabaseApiFailed(database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> ChangeConsistencyAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string consistency,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        if (database.Length == 0 || consistency is not (DatabaseConsistency.Eventual or DatabaseConsistency.Regional or DatabaseConsistency.Strong))
        {
            return new DatabaseValidationFailed("Choose what happens when two writes conflict.");
        }

        return await sdk.Projects.SetDatabaseConsistencyAsync(projectId, database, consistency, cancellationToken) switch
        {
            DatabaseInfo => new DatabaseMutated(database, "Setting saved", $"{database} uses the new setting on every server."),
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
                backup.Label is { Length: > 0 } label
                    ? $"Saved {label} ({DashboardFormat.Bytes(backup.CompressedBytes)}) of {input.Database}."
                    : $"Saved a {DashboardFormat.Bytes(backup.CompressedBytes)} snapshot of {input.Database}.",
                DatabasesRoutes.BackupFormId),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> RestoreBackupAsync(
        TerraScaleClient sdk,
        string projectId,
        BackupTargetInput input,
        string confirmName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(confirmName);
        if (input.Database.Length == 0 || input.BackupId.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a backup to restore.");
        }

        if (TypedNameRefusal(input.Database, confirmName, "Type the database name to confirm the restore.", "Nothing was restored.") is { } refused)
        {
            return new DatabaseValidationFailed(refused);
        }

        return await sdk.Database(projectId, input.Database).RestoreBackupAsync(input.BackupId, cancellationToken) switch
        {
            RestoreBackupResponse result => new DatabaseMutated(
                input.Database,
                "Backup restored",
                $"{result.DatabaseName} now holds the data from the backup."),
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
            BackupDeletedResponse => new DatabaseMutated(input.Database, "Backup deleted", $"The backup of {input.Database} was removed."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    private async Task<DatabaseDetail> DetailAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string requestedCollection,
        string range,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var db = sdk.Database(projectId, database);
        var infoTask = sdk.Projects.GetDatabaseAsync(projectId, database, cancellationToken);
        var backupsTask = db.GetBackupListAsync(cancellationToken);
        var analyticsTask = sdk.Analytics.GetAnalyticsAsync(projectId, new AnalyticsRange(range), database, cancellationToken);
        var channelsTask = options.ChannelsEnabled ? ChannelsAsync(db, cancellationToken) : Task.FromResult(ChannelOverview.Cold);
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
            Channels = await channelsTask,
            Consistency = await infoTask is DatabaseDetails info ? info.Consistency : null,
            IsTenant = await infoTask is DatabaseDetails { Tenant: not null },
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
