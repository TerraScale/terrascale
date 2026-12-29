using TerraScale.Dashboard.Pages.Admin.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppSectionRender(Type ComponentType, IReadOnlyDictionary<string, object?> Parameters)
{
    public Dictionary<string, object> ToComponentParameters()
    {
        var copy = new Dictionary<string, object>(Parameters.Count, StringComparer.Ordinal);
        foreach (var (key, value) in Parameters)
        {
            if (value is not null)
            {
                copy[key] = value;
            }
        }

        return copy;
    }
}

public sealed record AppSectionUnavailable(AppSection Section, string Title, string Message);

public sealed record AppNoBody
{
    public static AppNoBody Instance { get; } = new();
}

public sealed record AppSectionContext(
    TerraScaleClient Client,
    string ProjectId,
    HostedReleaseAppInfo App,
    bool CanManage,
    bool IsOwner,
    WorkspaceView View,
    DateTimeOffset Now,
    string PageUrl,
    string RefreshUrl);

public sealed record AppListPanelContext(
    TerraScaleClient Client,
    string ProjectId,
    bool CanManage,
    bool IsOwner,
    WorkspaceView View,
    DateTimeOffset Now,
    string PageUrl,
    string RefreshUrl);

public interface IAppSectionProvider
{
    AppSection Section { get; }

    ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken);
}

public interface IAppListPanelProvider
{
    AppsListPanel Panel { get; }

    ValueTask<AppSectionRender> LoadAsync(AppListPanelContext context, CancellationToken cancellationToken);
}

public readonly union AppShellBody(
    AppOverviewModel,
    AppReleasesModel,
    AppSettingsModel,
    AppSectionRender,
    AppSectionUnavailable,
    AppNoBody);

public sealed record AppShellModel(
    string ProjectId,
    string Name,
    AppSection Section,
    bool CanManage,
    bool IsOwner,
    HostedReleaseAppInfo? App,
    AppRolloutInfo? Rollout,
    HostedRollbackGuardInfo? RollbackGuard,
    AppShellBody Body,
    DateTimeOffset Now,
    DashboardError? Error = null,
    string? RetryUrl = null)
{
    internal IReadOnlyList<AdminAppSuspension> Suspensions { get; init; } = [];

    internal DashboardUser? Viewer { get; init; }

    public string ListUrl => AppsRoutes.ListUrl(ProjectId);

    public string Url(AppSection section, params ReadOnlySpan<(string Name, string? Value)> extra) =>
        AppsRoutes.AppUrl(ProjectId, Name, section, extra);

    internal string? TenantId { get; init; }

    public string RefreshUrl => AppsRoutes.FragmentUrl(ProjectId, Name, Section, AppsListPanel.Apps, ("tenantId", TenantId));

    public string StatusLabel => App switch
    {
        null => "Unavailable",
        { NeedsRedeploy: true } => "Needs redeploy",
        { Version.Length: 0 } => "Not live",
        _ when Rollout is not null => $"Rolling out {Rollout.Percentage}%",
        _ => "Live",
    };

    public string StatusTone => App switch
    {
        null => DashboardTones.Muted,
        { NeedsRedeploy: true } => DashboardTones.Warn,
        { Version.Length: 0 } => DashboardTones.Muted,
        _ when Rollout is not null => DashboardTones.Info,
        _ => DashboardTones.Ok,
    };
}
