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
    DashboardError? BackupsError);

public sealed record DatabasesModel(
    string ProjectId,
    IReadOnlyList<DatabaseInfo> Databases,
    DatabaseDetail? Detail,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent)
{
    public string ActionUrl(string action) => DashboardTabs.ActionUrl(DatabasesView.Key, action, ProjectId);

    public string SelectUrl(string database) => DatabasesView.SelectUrl(ProjectId, database);

    public string ExplorerUrl(string database, string? collection) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl("explorer", ProjectId), ("db", database), ("col", collection));

    public string BackupDownloadUrl(string database, string backupId) =>
        $"/projects/{Uri.EscapeDataString(ProjectId)}/databases/{Uri.EscapeDataString(database)}/backups/{Uri.EscapeDataString(backupId)}/download";
}

public static class DatabasesView
{
    public const string Key = "databases";
    public const string DatabaseField = "db";

    public static string SelectUrl(string projectId, string database) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseField, database));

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
            return new DatabasesModel(projectId, [], null, actionError, now, trigger);
        }

        var listed = await scope.Client.Projects.ListDatabasesAsync(projectId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<DatabaseInfo> databases => new DatabasesModel(
                projectId,
                databases,
                await DetailAsync(scope.Client, projectId, Select(databases, requested), cancellationToken),
                actionError,
                now,
                trigger),
            ApiFailure failure => new DatabasesModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger),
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
        var backupsTask = db.ListBackupsAsync(cancellationToken);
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
        var (backups, backupsError) = backupsOutcome switch
        {
            IReadOnlyList<BackupInfo> items => (items, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<BackupInfo>)[], DashboardErrorMapper.Map(failure)),
        };
        return new DatabaseDetail(database, storage, storageError, collections, collectionsError, backups, backupsError);
    }
}
