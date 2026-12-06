using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases;

public sealed record DatabaseDetail(
    string Name,
    DatabaseStorageStatus? Storage,
    DashboardError? StorageError,
    IReadOnlyList<CollectionDefinition> Collections,
    DashboardError? CollectionsError,
    IReadOnlyList<BackupInfo> Backups,
    BackupSchedule? BackupSchedule,
    DashboardError? BackupsError);

public sealed record DatabasesModel(
    string ProjectId,
    IReadOnlyList<DatabaseInfo> Databases,
    DatabaseDetail? Detail,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    DiscoveryCapabilities? Capabilities)
{
    public static bool CanEvict(DatabaseStorageStatus? storage) =>
        storage is { TieringEnabled: true } && !string.Equals(storage.Tier, StorageTiers.Cold, StringComparison.Ordinal);

    public static bool CanHydrate(DatabaseStorageStatus? storage) =>
        storage is not null && string.Equals(storage.Tier, StorageTiers.Cold, StringComparison.Ordinal);

    public string BackupScheduleText(DatabaseDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        if (Capabilities?.Backups is { Enabled: false })
        {
            return "Automatic backups: unavailable · backups are disabled on this deployment";
        }

        return detail.BackupSchedule switch
        {
            { Enabled: true } schedule => $"Automatic backups: every {schedule.IntervalHours}h · keep {Snapshots(schedule.RetentionCount)}{(schedule.RetentionDays > 0 ? $" / {schedule.RetentionDays} days" : string.Empty)}",
            { Enabled: false } => "Automatic backups: off · manual snapshots only",
            null => "Automatic backups: status unavailable",
        };
    }

    public static bool BackupScheduleEnabled(DatabaseDetail detail) => detail is { BackupSchedule.Enabled: true };

    private static string Snapshots(int count) => count == 1 ? "1 snapshot" : $"{count} snapshots";

    public string ActionUrl(string action) => DashboardTabs.ActionUrl(DatabasesView.Key, action, ProjectId);

    public string SelectUrl(string database) => DatabasesView.SelectUrl(ProjectId, database);

    public string FragmentUrl(string database) => DatabasesView.FragmentUrl(ProjectId, database);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([DatabasesView.Key, ProjectId, action, .. keys]);

    public string ExplorerUrl(string database, string? collection) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl("explorer", ProjectId), ("db", database), ("col", collection));

    public string BackupDownloadUrl(string database, string backupId) =>
        $"/projects/{Uri.EscapeDataString(ProjectId)}/databases/{Uri.EscapeDataString(database)}/backups/{Uri.EscapeDataString(backupId)}/download";
}

public static class DatabasesView
{
    public const string Key = "databases";
    public const string DatabaseField = "db";
    public const string CreateFormId = "databases-create-form";
    public const string BackupFormId = "database-backup-form";
    public const string CollectionFormId = "schema-create-collection";
    public const string FieldFormId = "schema-add-field";
    public const string RelationFormId = "schema-add-relation";
    public const string IndexFormId = "schema-create-index";

    public static string SelectUrl(string projectId, string database) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseField, database));

    public static string FragmentUrl(string projectId, string database) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (DatabaseField, database));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        string requestedDatabase,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var model = await LoadAsync(scope, requestedDatabase, now, trigger, actionError, cancellationToken);
        await DashboardResponses.PatchTabAsync<DatabasesTab>(
            writer,
            DashboardResponses.Parameters((nameof(DatabasesTab.Model), model)),
            cancellationToken);
    }

    public static WorkspaceRender For(DashboardTabScope scope, string database, TimeProvider timeProvider) =>
        (writer, error, cancellationToken) => RenderAsync(writer, scope, database, timeProvider.GetUtcNow(), null, error, cancellationToken);

    private static async ValueTask<DatabasesModel> LoadAsync(
        DashboardTabScope scope,
        string requested,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        var projectId = scope.RequireProjectId;
        if (projectId.Length == 0)
        {
            return new DatabasesModel(projectId, [], null, actionError, now, trigger, null);
        }

        var listedTask = scope.Client.Projects.ListDatabasesAsync(projectId, cancellationToken);
        var discoveryTask = scope.Client.Discovery.GetDiscoveryAsync(cancellationToken);
        await Task.WhenAll(listedTask, discoveryTask);
        var capabilities = await discoveryTask switch
        {
            DiscoveryResponse discovery => discovery.Capabilities,
            ApiFailure => null,
        };
        return await listedTask switch
        {
            IReadOnlyList<DatabaseInfo> databases => new DatabasesModel(
                projectId,
                databases,
                await DetailAsync(scope.Client, projectId, Select(databases, requested), cancellationToken),
                actionError,
                now,
                trigger,
                capabilities),
            ApiFailure failure => new DatabasesModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger, capabilities),
        };
    }

    private static string? Select(IReadOnlyList<DatabaseInfo> databases, string requested) =>
        databases.FirstOrDefault(d => string.Equals(d.Name, requested, StringComparison.Ordinal))?.Name
            ?? (databases.Count > 0 ? databases[0].Name : null);

    private static async Task<DatabaseDetail?> DetailAsync(TerraScaleClient client, string projectId, string? database, CancellationToken cancellationToken)
    {
        if (database is null)
        {
            return null;
        }

        var db = client.Database(projectId, database);
        var storageTask = db.GetStorageAsync(cancellationToken);
        var collectionsTask = db.ListCollectionsAsync(cancellationToken);
        var backupsTask = db.GetBackupListAsync(cancellationToken);
        await Task.WhenAll(storageTask, collectionsTask, backupsTask);
        var storageOutcome = await storageTask;
        var collectionsOutcome = await collectionsTask;
        var backupsOutcome = await backupsTask;
        var (storage, storageError) = storageOutcome switch
        {
            DatabaseStorageStatus status => (status, (DashboardError?)null),
            ApiFailure failure => ((DatabaseStorageStatus?)null, DashboardErrorMapper.Map(failure)),
        };
        var (collections, collectionsError) = collectionsOutcome switch
        {
            IReadOnlyList<CollectionDefinition> items => (items, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<CollectionDefinition>)[], DashboardErrorMapper.Map(failure)),
        };
        var (backups, schedule, backupsError) = backupsOutcome switch
        {
            BackupList list => (list.Items, list.Schedule, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<BackupInfo>)[], (BackupSchedule?)null, DashboardErrorMapper.Map(failure)),
        };
        return new DatabaseDetail(database, storage, storageError, collections, collectionsError, backups, schedule, backupsError);
    }
}
