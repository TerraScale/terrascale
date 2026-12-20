using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Overview.Models;

public static class OverviewRoutes
{
    public const string Key = DashboardTabs.DefaultKey;

    public const string RangeQuery = "range";

    public const string DefaultRange = "24h";

    public const string TrafficRoute = "/app/_/overview/traffic";

    public const string TrafficId = "overview-traffic";

    public const string ConnectRoute = "/app/_/overview/connect";

    public const string ConnectId = "overview-connect";

    public const string ConnectBodyId = "overview-connect-body";

    public const int ActivityLimit = 6;

    public const int EndpointLimit = 5;

    public static readonly IReadOnlyList<string> Ranges = ["1h", "24h", "7d", "30d"];

    public static readonly string OpenConnect =
        $"$_overviewTab = 'connect'; history.replaceState(history.state, '', '{DashboardTabs.ConnectAnchor}'); requestAnimationFrame(() => document.getElementById('tab-overview-connect')?.focus())";

    public static string PageUrl(string tab, string projectId, string anchor = "") => DashboardTabs.PageUrl(tab, projectId) + anchor;

    public static string RangeOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return RangeOf(view[RangeQuery]);
    }

    public static string RangeOf(string? requested) =>
        requested is { Length: > 0 } && Ranges.Contains(requested, StringComparer.Ordinal) ? requested : DefaultRange;

    public static string RangeUrl(string projectId, string range) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (RangeQuery, range == DefaultRange ? null : range));

    public static string TrafficUrl(string projectId, string range) =>
        WorkspaceExpressions.WithQuery(
            $"{TrafficRoute}?{DashboardTabs.ProjectQuery}={Uri.EscapeDataString(projectId)}",
            (RangeQuery, range == DefaultRange ? null : range));

    public static string TrafficSelector(string projectId) =>
        $"{DashboardTabs.MainSelector}[data-tab='{Key}'][data-project='{Uri.EscapeDataString(projectId)}'] #{TrafficId}";

    public static string ConnectUrl(string projectId) =>
        $"{ConnectRoute}?{DashboardTabs.ProjectQuery}={Uri.EscapeDataString(projectId)}";

    public static string ConnectSelector(string projectId) =>
        $"{DashboardTabs.MainSelector}[data-tab='{Key}'][data-project='{Uri.EscapeDataString(projectId)}'] #{ConnectBodyId}";
}

public readonly record struct OverviewCount(int? Value, string Detail, bool AtLeast = false)
{
    public string Display => Value is { } count ? (AtLeast ? $"{DashboardFormat.Count(count)}+" : DashboardFormat.Count(count)) : "—";

    public static OverviewCount Restricted => new(null, "Owners and admins only");

    public static OverviewCount Unavailable => new(null, "Could not load");

    public static OverviewCount HostingOff => new(null, "App hosting is off on this server");
}

public sealed record OverviewResource(string Id, string Label, string Icon, OverviewCount Count, string Href);

public sealed record OverviewModel(
    ProjectInfo Project,
    OverviewTraffic Traffic,
    IReadOnlyList<OverviewResource> Resources,
    IReadOnlyList<AuditLogEntry> Activity,
    DashboardError? ActivityError,
    bool CanViewActivity)
{
    public string ProjectId => Project.Id;

    public bool CanManage => ProjectsModel.CanManageKeys(Project);

    public bool CanWrite => ProjectsModel.CanCreateDatabase(Project);

    public string RoleLabel => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(ProjectsModel.RoleOf(Project));

    public string KindLabel => ProjectsModel.KindOf(Project) + " project";

    public string TeamAuditUrl => DashboardTabs.PageUrl(DashboardTabs.Audit, ProjectId);

    public int? ApiKeyCount => Resources.FirstOrDefault(static resource => resource.Id == "overview-keys")?.Count.Value;

    public bool NeedsFirstConnection =>
        !Project.IsPlatform
        && Traffic.Loaded
        && !Traffic.HasTraffic
        && ApiKeyCount is 0;

    public static string AuditTone(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.Contains("delete", StringComparison.OrdinalIgnoreCase)
            || action.Contains("revoke", StringComparison.OrdinalIgnoreCase)
            || action.Contains("remove", StringComparison.OrdinalIgnoreCase))
        {
            return DashboardTones.Danger;
        }

        return action.Contains("create", StringComparison.OrdinalIgnoreCase)
            || action.Contains("accept", StringComparison.OrdinalIgnoreCase)
            || action.Contains("invite", StringComparison.OrdinalIgnoreCase)
            ? DashboardTones.Ok
            : DashboardTones.Info;
    }
}
