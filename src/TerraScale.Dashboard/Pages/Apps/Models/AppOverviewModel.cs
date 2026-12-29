namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppAttentionItem(
    string Tone,
    string Icon,
    string Title,
    string Message,
    string? ActionLabel = null,
    string? ActionUrl = null);

public sealed record AppOverviewModel(
    string ProjectId,
    HostedReleaseAppInfo App,
    bool CanManage,
    DateTimeOffset Now,
    HostedReleaseInfo? ActiveRelease,
    DateTimeOffset? ActiveSince,
    AppMetricsTotals? HourTotals,
    DashboardError? MetricsError,
    AppRolloutInfo? Rollout,
    HostedRollbackGuardInfo? RollbackGuard,
    int PreviewCount,
    IReadOnlyList<AppAttentionItem> Attention)
{
    public string ReleasesUrl => AppsRoutes.AppUrl(ProjectId, App.Name, AppSection.Releases);

    public string TrafficUrl => AppsRoutes.AppUrl(ProjectId, App.Name, AppSection.Traffic);

    public string RoutesUrl => AppsRoutes.AppUrl(ProjectId, App.Name, AppSection.Routes);

    public string TriggersUrl => AppsRoutes.AppUrl(ProjectId, App.Name, AppSection.Triggers);

    public string RetryUrl => AppsRoutes.AppUrl(ProjectId, App.Name, AppSection.Overview);

    public bool IsLive => !App.NeedsRedeploy && App.Version.Length > 0;

    public string? SafeUrl => AppFormat.SafeHttpUrl(App.Url);
}
