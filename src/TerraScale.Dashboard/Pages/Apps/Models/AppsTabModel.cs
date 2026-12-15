using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppsTabModel(
    string ProjectId,
    IReadOnlyList<HostedAppInfo> Apps,
    bool CanManage,
    DashboardError? Error = null,
    IReadOnlyList<string>? Databases = null)
{
    public const string Tab = "apps";
    public const string Rollback = "rollback";
    public const string Deploy = "deploy";
    public const string Delete = "delete";
    public const int MaxAppsPerProject = 10;
    public const string CreateDrawerId = "create-app-drawer";
    public const string NamePattern = @"[a-z](?:[a-z0-9\-]{0,30}[a-z0-9])?";
    public const string NameRule = "Use 1–32 lowercase letters, digits or hyphens. Begin with a letter and end with a letter or digit.";

    public string PageUrl => DashboardTabs.PageUrl(Tab, ProjectId);

    public string RefreshUrl => DashboardTabs.FragmentUrl(Tab, ProjectId);

    public string RollbackUrl => DashboardTabs.ActionUrl(Tab, Rollback, ProjectId);

    public string DeployUrl => DashboardTabs.ActionUrl(Tab, Deploy, ProjectId);

    public string DeleteUrl => DashboardTabs.ActionUrl(Tab, Delete, ProjectId);

    public IReadOnlyList<string> DatabaseNames => Databases ?? [];

    public bool MoreDatabases { get; init; }

    public int TotalReleases => Apps.Sum(static app => app.Releases.Count);

    public int ActiveDeployments => Apps.Count(static app => app.Version.Length > 0);

    public DateTimeOffset? LatestUpdatedAt => Apps.Count > 0 ? Apps.Max(static app => app.UpdatedAt) : null;

    public string DeleteSubmitExpression => $"el.closest('dialog')?.close(); {ConsoleActions.Submit(DeleteUrl)}";

    public string CliQuickstart =>
        $"ts new my-app\ncd my-app\nts dev\nts deploy --project {ProjectId}";

    public static string UploadId(string? app) => app is null ? "create-app" : "deploy-app-" + app;

    public static string DeleteDialogId(string app) => "delete-app-" + app;

    public static string DeployPanelId(string app) => "deploy-panel-" + app;

    public static string SignalKey(string? app) => app is null ? "create" : app.Replace('-', '_');

    public static string ShortVersion(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version[..Math.Min(version.Length, 12)];
    }

    public static AppRelease? ActiveRelease(HostedAppInfo app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Releases.FirstOrDefault(release => string.Equals(release.Version, app.Version, StringComparison.Ordinal));
    }

    public static string DisplayHost(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            return address;
        }

        var authority = uri.IsDefaultPort ? uri.Host : string.Create(CultureInfo.InvariantCulture, $"{uri.Host}:{uri.Port}");
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.Length > 0 ? $"{authority}{path}" : authority;
    }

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
