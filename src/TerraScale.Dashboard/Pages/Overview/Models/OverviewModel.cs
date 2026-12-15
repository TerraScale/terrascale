using TerraScale.Dashboard.Pages.Analytics.Models;
using TerraScale.Dashboard.Pages.Projects.Models;

namespace TerraScale.Dashboard.Pages.Overview.Models;

public static class OverviewRoutes
{
    public const string Key = DashboardTabs.DefaultKey;

    public const string TrafficRange = "24h";


    public const int ActivityLimit = 6;

    public static string PageUrl(string tab, string projectId, string anchor = "") => DashboardTabs.PageUrl(tab, projectId) + anchor;
}

public readonly record struct OverviewCount(int? Value, string Detail, bool AtLeast = false)
{
    public string Display => Value is { } count ? (AtLeast ? $"{DashboardFormat.Count(count)}+" : DashboardFormat.Count(count)) : "—";

    public static OverviewCount Restricted => new(null, "Owners and admins only");

    public static OverviewCount Unavailable => new(null, "Could not load");
}

public sealed record OverviewResource(string Id, string Label, string Icon, OverviewCount Count, string Href);

public sealed record OverviewStep(string Id, string Title, string Description, bool Done, string Href, string ActionLabel, bool InPage = false);

public sealed record OverviewModel(
    ProjectInfo Project,
    MetricsSummary? Traffic,
    DashboardError? TrafficError,
    IReadOnlyList<OverviewResource> Resources,
    IReadOnlyList<OverviewStep> Steps,
    IReadOnlyList<AuditLogEntry> Activity,
    DashboardError? ActivityError,
    bool CanViewActivity)
{
    public string ProjectId => Project.Id;

    public bool CanManage => ProjectsModel.CanManageKeys(Project);

    public bool CanWrite => ProjectsModel.CanCreateDatabase(Project);

    public string RoleLabel => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(ProjectsModel.RoleOf(Project));

    public string KindLabel => ProjectsModel.KindOf(Project) + " project";

    public int StepsDone => Steps.Count(static step => step.Done);

    public bool SetupComplete => Steps.Count > 0 && StepsDone == Steps.Count;

    public long Requests => Traffic?.Requests ?? 0L;

    public string RequestsDisplay => Traffic is { } traffic ? DashboardFormat.Compact(traffic.Requests) : "—";

    public string ErrorRateDisplay => Traffic is { } traffic ? AnalyticsRoutes.ErrorRate(traffic.ErrorRate) : "—";

    public string ErrorsDetail => Traffic is { } traffic
        ? $"{DashboardFormat.Count(traffic.Errors)} failed {(traffic.Errors == 1 ? "request" : "requests")}"
        : "Traffic unavailable";

    public string ErrorTone => Traffic switch
    {
        { Requests: > 0, ErrorRate: >= 0.05d } => DashboardTones.Danger,
        { Requests: > 0, ErrorRate: >= 0.01d } => DashboardTones.Warn,
        _ => DashboardTones.Muted,
    };

    public string LatencyDisplay => Traffic is { Requests: > 0 } traffic ? AnalyticsRoutes.Milliseconds(traffic.P95Ms) : "—";

    public string LatencyDetail => Traffic switch
    {
        null => "Traffic unavailable",
        { Requests: > 0 } traffic => $"p50 {AnalyticsRoutes.Milliseconds(traffic.P50Ms)} · p99 {AnalyticsRoutes.Milliseconds(traffic.P99Ms)}",
        _ => "No requests yet",
    };

    public long StoredBytes => Traffic is { } traffic ? traffic.HotDbBytes + traffic.ColdDbBytes + traffic.BlobBytes : 0L;

    public string StoredDisplay => Traffic is null ? "—" : DashboardFormat.Bytes(StoredBytes);

    public string StoredDetail => Traffic is { } traffic
        ? $"Documents {DashboardFormat.Bytes(traffic.HotDbBytes + traffic.ColdDbBytes)} · Files {DashboardFormat.Bytes(traffic.BlobBytes)}"
        : "Storage unavailable";

    public string MetricsUrl => DashboardTabs.PageUrl(DashboardTabs.MetricsKey, ProjectId);

    public string TeamAuditUrl => $"{DashboardTabs.PageUrl("team", ProjectId)}&section=audit#team-audit";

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
