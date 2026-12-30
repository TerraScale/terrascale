using TerraScale.Dashboard.Pages.Audit.ViewModels;
using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Overview.Models;

public static class OverviewRoutes
{
    public const string Key = DashboardTabs.DefaultKey;

    public const string RangeQuery = "range";

    public const string DefaultRange = "24h";

    public const string LongestRange = "30d";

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

public sealed record OverviewAppSpotlight(
    string App,
    string Url,
    long Requests,
    long Errors,
    double ErrorRate,
    double P95Ms,
    long LatencySamples,
    bool IsRising,
    string RisingSummary,
    string Href);

public sealed record OverviewAppsSummary(
    string Range,
    bool MetricsAvailable,
    DashboardError? Error,
    ProjectAppsMetricsTotals? Totals,
    AppMetricsCoverage? Coverage,
    int PlanAppLimit,
    string? PlanName,
    OverviewAppSpotlight? BusiestApp,
    OverviewAppSpotlight? MostFailingApp,
    int DegradedCount,
    int RisingCount,
    int? NewIssuesCount,
    int? FiringAlertsCount,
    string AppsUrl,
    string IssuesUrl,
    string AlertsUrl,
    string? FirstLiveAppUrl)
{
    public bool HasServerData => MetricsAvailable && Totals is not null && (Coverage is null || Coverage.Complete || Coverage.Nodes.Count > 0);

    public bool HasMissingServers => Coverage is { } c && (c.Missing.Count == 0 ? !c.Complete : c.Missing.Any(static node => node.Reason != FirstPaint.PendingReason));

    public bool HasTotalLatency => HasServerData && Totals is { LatencySamples: >= 20 };

    public int AppCount => Totals?.Apps ?? 0;

    public int NeedsRedeployCount => Totals?.NeedsRedeploy ?? 0;
}

public sealed record OverviewModel(
    ProjectInfo Project,
    OverviewTraffic Traffic,
    IReadOnlyList<OverviewResource> Resources,
    IReadOnlyList<AuditLogEntry> Activity,
    AuditNames ActivityNames,
    DashboardError? ActivityError,
    bool CanViewActivity,
    bool NeverRequested,
    OverviewAppsSummary? Apps = null)
{
    public string ProjectId => Project.Id;

    public bool CanManage => ProjectsModel.CanManageKeys(Project);

    public string RoleLabel => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(ProjectsModel.RoleOf(Project));

    public string KindLabel => ProjectsModel.KindOf(Project) + " project";

    public string TeamAuditUrl => DashboardTabs.PageUrl(DashboardTabs.Audit, ProjectId);

    public static readonly TimeSpan StartWindow = TimeSpan.FromDays(7);

    public static readonly TimeSpan TrafficMemory = TimeSpan.FromDays(29);

    public int? ApiKeyCount => CountOf("overview-keys");

    public int? DatabaseCount => CountOf("overview-databases");

    public bool Starting =>
        NeverRequested
        && (ApiKeyCount is 0 || DatabaseCount is 0 || Traffic.LoadedAt - Project.CreatedAt < StartWindow);

    private int? CountOf(string id) => Resources.FirstOrDefault(resource => resource.Id == id)?.Count.Value;
}
