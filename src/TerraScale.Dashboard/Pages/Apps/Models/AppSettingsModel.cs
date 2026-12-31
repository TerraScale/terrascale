using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppSettingsModel(
    string ProjectId,
    HostedReleaseAppInfo App,
    bool CanManage,
    DateTimeOffset Now,
    HostedRollbackGuardInfo? RollbackGuard,
    DashboardError? RollbackGuardError)
{
    internal Endpoints.RepositoryTrust[]? Repositories { get; init; }

    public string DeleteUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.DeleteAction);

    public string DeleteDialogId => "delete-app-" + App.Name;

    public string DeleteSubmitExpression => ConsoleActions.Submit(DeleteUrl);

    public string AutoRollbackSetUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.AutoRollbackSetAction);

    public string AutoRollbackDisableUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.AutoRollbackDisableAction);

    public string PageUrl => AppsRoutes.AppUrl(ProjectId, App.Name, AppSection.Settings);

    public string DeleteMessage
    {
        get
        {
            var releases = App.Releases.Count switch
            {
                0 => "the app",
                1 => "its only release",
                var count => $"all {DashboardFormat.Count(count)} releases",
            };
            return $"This permanently deletes {App.Name}, {releases}, secrets, jobs, and active sessions. {AppFormat.DisplayHost(App.Url)} stops answering right away. This cannot be undone.";
        }
    }
}
