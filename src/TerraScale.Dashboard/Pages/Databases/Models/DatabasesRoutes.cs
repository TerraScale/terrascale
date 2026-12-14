using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record DatabaseFrameTab(string Key, string Label, string Icon);

public static class DatabasesRoutes
{
    public const string Key = "databases";
    public const string DatabaseField = "db";
    public const string CollectionField = "col";
    public const string CreateFormId = "databases-create-form";
    public const string BackupFormId = "database-backup-form";
    public const string CollectionFormId = "schema-create-collection";
    public const string FieldFormId = "schema-add-field";
    public const string RelationFormId = "schema-add-relation";
    public const string IndexFormId = "schema-create-index";
    public const string RangeField = "range";
    public const string DefaultRange = "24h";
    public const string DocumentsTab = "documents";
    public const string WebhooksTab = "webhooks";
    public const string ExplorerKey = "explorer";
    public const string WebhooksKey = "webhooks";
    public const string CreateCollectionSlideOverId = "databases-create-collection-slideover";

    public static IReadOnlyList<DatabaseFrameTab> FrameTabs { get; } =
    [
        new("overview", "Overview", "LayoutDashboard"),
        new(DocumentsTab, "Documents", "Table"),
        new("collections", "Collections", "Layers"),
        new("schema", "Schema", "Sliders"),
        new(WebhooksTab, "Webhooks", "RadioTower"),
        new("backups", "Backups", "Archive"),
        new("regions", "Regions", "Globe"),
        new("connect", "Connect", "Terminal"),
        new("danger", "Settings", "Settings"),
    ];

    public static IReadOnlyList<string> Ranges { get; } = ["1h", "24h", "7d", "30d"];

    public static string RangeOf(string raw) => Ranges.Contains(raw, StringComparer.Ordinal) ? raw : DefaultRange;

    public static bool IsInPage(string tab) => tab is not (DocumentsTab or WebhooksTab);

    public static string ListUrl(string projectId) => DashboardTabs.PageUrl(Key, projectId);

    public static string DocumentsUrl(string projectId, string database, string? collection = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(ExplorerKey, projectId), (DatabaseField, database), (CollectionField, collection));

    public static string WebhooksUrl(string projectId, string database) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(WebhooksKey, projectId), (DatabaseField, database));

    public static string TabUrl(string projectId, string database, string tab, string? collection = null) => tab switch
    {
        DocumentsTab => DocumentsUrl(projectId, database, collection),
        WebhooksTab => WebhooksUrl(projectId, database),
        "overview" => SelectUrl(projectId, database),
        _ => $"{SelectUrl(projectId, database, collection)}#db-{tab}",
    };

    public static string? FormId(string? form, string projectId, string database = "", string collection = "") =>
        form is null ? null
        : form == CreateFormId ? $"{form}-{projectId}"
        : form is BackupFormId or CollectionFormId ? $"{form}-{projectId}-{database}"
        : $"{form}-{projectId}-{database}-{collection}";

    public static string RangeUrl(string projectId, string database, string range) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseField, database), (RangeField, range == DefaultRange ? null : range));

    public static string RangeFragmentUrl(string projectId, string database, string range) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (DatabaseField, database), (RangeField, range == DefaultRange ? null : range));

    public static string SelectUrl(string projectId, string database, string? collection = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseField, database), (CollectionField, collection));

    public static string FragmentUrl(string projectId, string database, string? collection = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (DatabaseField, database), (CollectionField, collection));

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "databases")
            || live.Kind is DashboardLiveKinds.BackupCompleted
            or DashboardLiveKinds.BackupFailed
            or DashboardLiveKinds.BackupRestored
            or DashboardLiveKinds.BackupDeleted
            or DashboardLiveKinds.DatabaseDeleted
            or DashboardLiveKinds.ProjectDeleted;
    }
}
