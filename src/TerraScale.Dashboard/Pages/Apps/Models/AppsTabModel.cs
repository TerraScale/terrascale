using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppsTabModel(
    string ProjectId,
    IReadOnlyList<HostedAppInfo> Apps,
    bool CanManage,
    StacksPanelModel? Stacks,
    IReadOnlyList<string> Regions,
    DashboardError? Error = null)
{
    public const string Tab = "apps";
    public const string StacksRoute = "/app/_/tabs/apps/stacks";
    public const string Rollback = "rollback";
    public const string StackRollback = "stack-rollback";
    public const string Deploy = "deploy";

    public string PageUrl => DashboardTabs.PageUrl(Tab, ProjectId);

    public string RefreshUrl => DashboardTabs.FragmentUrl(Tab, ProjectId);

    public string RollbackUrl => DashboardTabs.ActionUrl(Tab, Rollback, ProjectId);

    public string DeployUrl => DashboardTabs.ActionUrl(Tab, Deploy, ProjectId);

    public static string UploadId(string? app) => app == null ? "create-app" : "deploy-app-" + app;

    public static string ShortVersion(string version) => version[..Math.Min(version.Length, 12)];

    public string ConfirmRollback(HostedAppInfo app, AppRelease release)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(release);
        return ConsoleActions.ConfirmSubmit(
            RollbackUrl,
            $"Version {ShortVersion(release.Version)} will replace {ShortVersion(app.Version)} immediately. The app will keep its current data.",
            $"Roll back {app.Name}?",
            "Roll back");
    }
}
