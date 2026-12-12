using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record StacksPanelModel(
    string ProjectId,
    IReadOnlyList<StackInfo> Items,
    bool CanManage,
    DashboardError? Error = null)
{
    public string PanelId => "stacks-" + DashboardBusy.Signal(ProjectId);

    public string CountId => "stacks-count-" + DashboardBusy.Signal(ProjectId);

    public string PageUrl => DashboardTabs.PageUrl(AppsTabModel.Tab, ProjectId);

    public string RefreshUrl => DashboardUrls.Append(AppsTabModel.StacksRoute, DashboardTabs.ProjectQuery, ProjectId);

    public string RollbackUrl => DashboardTabs.ActionUrl(AppsTabModel.Tab, AppsTabModel.StackRollback, ProjectId);

    public bool Deploying => Items.Any(static stack => stack.Status == "deploying");

    public bool Stopping => Items.Any(static stack => stack.Status == "stopping");

    public bool Polling => Deploying || Stopping;

    public string PollStatus => Deploying && Stopping
        ? "Refreshing regional status every 5 seconds during rollout and shutdown."
        : Stopping
            ? "Refreshing regional status every 5 seconds during shutdown."
            : "Refreshing regional status every 5 seconds during rollout.";

    public static string Tone(string status) =>
        status == "ready" ? DashboardTones.Ok :
        status is "deploying" or "stopping" ? DashboardTones.Info :
        status == "failed" ? DashboardTones.Danger :
        status == "degraded" ? DashboardTones.Warn : DashboardTones.Muted;

    public static (string Tone, string Text) ReleaseBadge(StackInfo stack, StackRelease release)
    {
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(release);
        if (release.Version == stack.ActiveVersion)
        {
            return (DashboardTones.Ok, "Active");
        }
        if (release.Version == stack.Version)
        {
            return stack.Status == "failed" ? (DashboardTones.Danger, "Failed")
                : stack.Status == "deploying" ? (DashboardTones.Info, "Deploying")
                : stack.Status == "stopping" ? (DashboardTones.Info, "Retiring")
                : (DashboardTones.Muted, "Requested");
        }
        return (DashboardTones.Muted, "Previous");
    }

    public string? RollbackLabel(StackInfo stack, StackRelease release)
    {
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(release);
        if (!CanManage || stack.Status == "stopping" || release.Version == stack.Version)
        {
            return null;
        }
        if (release.Version == stack.ActiveVersion)
        {
            return stack.Status == "deploying" ? "Cancel rollout" : stack.Status == "failed" ? "Keep active" : null;
        }
        return stack.Status == "deploying" ? null : "Roll back";
    }

    public string ConfirmRollback(StackInfo stack, StackRelease release)
    {
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(release);
        var target = AppsTabModel.ShortVersion(release.Version);
        var current = AppsTabModel.ShortVersion(stack.Version);
        if (release.Version == stack.ActiveVersion)
        {
            var failed = stack.Status == "failed";
            return ConsoleActions.ConfirmSubmit(RollbackUrl,
                failed ? $"Clear the failed rollout of {current} and keep {target} active. Any changes to volume data will remain."
                    : $"Stop rolling out {current} and keep {target} active. Any changes to volume data will remain.",
                failed ? $"Keep the active release of {stack.Name}?" : $"Cancel the rollout of {stack.Name}?",
                failed ? "Keep active" : "Cancel rollout");
        }

        var impact = release.Stateful
            ? "Services will restart and reuse the current volume data. Check that this version can read it."
            : "The previous release will start serving once its replicas are ready.";
        return ConsoleActions.ConfirmSubmit(RollbackUrl, $"Restore all services and region settings from {target}. {impact}",
            $"Roll back {stack.Name}?", "Roll back");
    }
}
