using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.Models;

public static class ProjectsRoutes
{
    public const string Key = "projects";

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return live.Kind is DashboardLiveKinds.ProjectDeleted
            || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "projects" or "project_members");
    }

    public static string PageUrl(string? projectId) => DashboardTabs.PageUrl(Key, projectId);

    public static string ActionUrl(string action, string? projectId) => DashboardTabs.ActionUrl(Key, action, projectId);

    public static string Busy(string action, string id) => DashboardBusy.Signal(Key, action, id);

    public static string SeedExplorerUrl(string projectId) =>
        WorkspaceExpressions.WithQuery(
            DashboardTabs.PageUrl("explorer", projectId),
            ("db", StarterSeedNames.Database),
            ("col", StarterSeedNames.Orders),
            ("include", StarterSeedNames.CustomerRelation));
}
