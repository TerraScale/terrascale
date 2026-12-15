using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record DatabaseFrameTab(string Key, string Label, string Icon);

public static class DatabasesRoutes
{
    public const string Key = "databases";
    public const string DatabaseField = "db";
    public const string ViewField = "view";
    public const string TenantField = "tenant";
    public const string SearchField = "q";
    public const string CursorField = "cursor";
    public const string TypeField = "type";
    public const string ScopeField = "scope";
    public const string EnvironmentField = "env";
    public const string ServiceField = "service";
    public const string TemplateField = "template";
    public const string VersionField = "version";
    public const string StateField = "state";
    public const string OverviewField = "overview";
    public const string BackField = "back";
    public const int MatchLimit = 5;
    public const string TenantCreateFormId = "databases-tenant-create";
    public const string TenantDatabaseFormId = "databases-tenant-database";
    public const string TenantTypeFormId = "databases-tenant-type";
    public const string SavedViewFormId = "databases-saved-view";
    public const string CreateSlideOverId = "databases-create-slideover";
    public const int PageSize = 50;
    public const string CollectionField = "col";
    public const string CreateFormId = "databases-create-form";
    public const string BackupFormId = "database-backup-form";
    public const string QueueFormId = "database-queue-form";
    public const string QueueSendFormId = "database-queue-send-form";
    public const string BroadcastFormId = "database-broadcast-form";
    public const string QueuesTab = "queues";
    public const string RealtimeTab = "realtime";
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
        new("schema", "Schema", "Sliders"),
        new(QueuesTab, "Queues", "Send"),
        new(RealtimeTab, "Realtime", "Activity"),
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

    public static string DocumentsUrl(string projectId, string database, string? collection = null, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(ExplorerKey, projectId), (DatabaseField, database), (CollectionField, collection), (TenantField, tenant));

    public static string WebhooksUrl(string projectId, string database, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(WebhooksKey, projectId), (DatabaseField, database), (TenantField, tenant));

    public static string TabUrl(string projectId, string database, string tab, string? collection = null, string? tenant = null) => tab switch
    {
        DocumentsTab => DocumentsUrl(projectId, database, collection, tenant),
        WebhooksTab => WebhooksUrl(projectId, database, tenant),
        "overview" => SelectUrl(projectId, database, null, tenant),
        _ => $"{SelectUrl(projectId, database, collection, tenant)}#db-{tab}",
    };

    public static string? FormId(string? form, string projectId, string database = "", string collection = "") =>
        form is null ? null
        : form is CreateFormId or TenantCreateFormId or TenantTypeFormId or SavedViewFormId ? $"{form}-{projectId}"
        : form is BackupFormId or CollectionFormId or TenantDatabaseFormId or BroadcastFormId or QueueFormId or QueueSendFormId ? $"{form}-{projectId}-{database}"
        : $"{form}-{projectId}-{database}-{collection}";

    public static string RangeUrl(string projectId, string database, string range, string? tenant = null, string? tab = null)
    {
        var url = WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseField, database), (TenantField, tenant), (RangeField, range == DefaultRange ? null : range));
        return tab is { Length: > 0 } and not "overview" ? $"{url}#db-{tab}" : url;
    }

    public static string RangeFragmentUrl(string projectId, string database, string range, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (DatabaseField, database), (TenantField, tenant), (RangeField, range == DefaultRange ? null : range));

    public static string SelectUrl(string projectId, string database, string? collection = null, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseField, database), (TenantField, tenant), (CollectionField, collection));

    public static string FragmentUrl(string projectId, string database, string? collection = null, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (DatabaseField, database), (TenantField, tenant), (CollectionField, collection));

    public static string DirectoryUrl(
        string projectId,
        string view,
        string? tenant = null,
        string? search = null,
        string? cursor = null) =>
        Directory(DashboardTabs.PageUrl(Key, projectId), view, tenant, search, cursor);

    public static string DirectoryFragmentUrl(
        string projectId,
        string view,
        string? tenant = null,
        string? search = null,
        string? cursor = null) =>
        Directory(DashboardTabs.FragmentUrl(Key, projectId), view, tenant, search, cursor);

    public static string TenantsUrl(string projectId, string? tenant = null, string? search = null) =>
        DirectoryUrl(projectId, DatabasesViews.Tenants, tenant, search);

    public static string TenantOverviewUrl(string projectId, string tenant) =>
        WorkspaceExpressions.WithQuery(TenantsUrl(projectId, tenant), (OverviewField, "1"));

    public static string ListingUrl(string projectId, DatabasesQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), query.Fields());
    }

    public static string ListingFragmentUrl(string projectId, DatabasesQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), query.Fields());
    }

    public static string ShortHandle(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.StartsWith(TenantHandlePrefix, StringComparison.Ordinal) && name.Length > TenantHandlePrefix.Length + 8
            ? $"{name[..(TenantHandlePrefix.Length + 6)]}…{name[^4..]}"
            : name;
    }

    public static bool IsTenantHandle(string name) =>
        name is { Length: > 0 } && name.StartsWith(TenantHandlePrefix, StringComparison.Ordinal);

    public const string TenantHandlePrefix = "tsdb_";

    private static string Directory(string baseUrl, string view, string? tenant, string? search, string? cursor) =>
        WorkspaceExpressions.WithQuery(
            baseUrl,
            (ViewField, view),
            (TenantField, view is DatabasesViews.Tenants or DatabasesViews.Schemas ? tenant : null),
            (SearchField, search),
            (CursorField, cursor));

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
