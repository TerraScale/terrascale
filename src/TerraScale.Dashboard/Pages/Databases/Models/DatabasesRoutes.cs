using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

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

    public static string? FormId(string? form, string projectId, string database = "", string collection = "") =>
        form is null ? null
        : form == CreateFormId ? $"{form}-{projectId}"
        : form is BackupFormId or CollectionFormId ? $"{form}-{projectId}-{database}"
        : $"{form}-{projectId}-{database}-{collection}";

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
