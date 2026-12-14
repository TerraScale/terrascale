using System.Collections.Frozen;

namespace TerraScale.Ui.Runtime;

public sealed record DashboardTab(string Key, string Label, string Section, string Icon, string Description, bool ProjectScoped, bool Live = true, bool InNav = true);

public static class DashboardTabs
{
    public const string DefaultKey = "overview";
    public const string ProjectsKey = "projects";
    public const string ConnectAnchor = "#overview-connect";
    public const string Team = "team";
    public const string TargetId = "ts-tab";
    public const string TargetSelector = "#ts-tab";
    public const string ToastId = "ts-toast";
    public const string ToastSelector = "#ts-toast";
    public const string ModalId = "ts-modal";
    public const string ModalSelector = "#ts-modal";
    public const string LiveSignal = "_tsLive";
    public const string NavSignal = "_navOpen";
    public const string TabSignal = "_tab";
    public const string ProjectSignal = "_projectId";
    public const string ProjectCountSignal = "_projectCount";
    public const string LoadingSignal = "_tabLoading";
    public const string FailedSignal = "_tabFailed";
    public const string DialogSignal = "_modalOpen";
    public const string MainId = "ts-main";
    public const string MainSelector = "#ts-main";
    public const string LinkId = "ts-tab-link";
    public const string LinkSelector = "#ts-tab-link";
    public const string NavigateRoute = "/app/_/navigate";
    public const string NavigateQuery = "to";
    public const string NavigationQuery = "nav";
    public const string ProjectQuery = "projectId";
    public const string WorkspaceSection = "Workspace";
    public const string PlatformSection = "Platform";
    public const string AccountSection = "Account";
    public const string MetricsKey = "metrics";

    private static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["analytics"] = MetricsKey,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static IReadOnlyList<DashboardTab> All { get; } =
    [
        new(DefaultKey, "Overview", WorkspaceSection, "LayoutDashboard", "Traffic, resources, recent activity and connection details for the selected project.", false, Live: false),
        new(ProjectsKey, "Projects", WorkspaceSection, "FolderKanban", "Create projects, switch context and review ownership.", false, InNav: false),
        new("databases", "Databases", WorkspaceSection, "Database", "Schema, Schemaless and Hybrid collections with relationships and indexes.", true),
        new("explorer", "Document Explorer", WorkspaceSection, "Search", "Query, insert, edit and delete documents through the SDK.", true),
        new("apps", "Apps", WorkspaceSection, "Rocket", "Manage hosted apps and releases.", true, Live: false),
        new("files", "Files", WorkspaceSection, "FolderOpen", "Buckets and objects stored in TerraScale object storage.", true),
        new("keys", "API Keys & OAuth", WorkspaceSection, "KeyRound", "Project API keys and OAuth applications.", true),
        new("auth", "Auth", WorkspaceSection, "ShieldCheck", "API keys, OAuth, members, invites, audit and feature gates.", true, Live: false),
        new(Team, "Team & Audit", WorkspaceSection, "Users", "Project members, roles, invites and the audit log.", true),
        new("billing", "Billing & Usage", PlatformSection, "CreditCard", "Plans, subscription status and account usage against your plan limits.", false),
        new(MetricsKey, "Metrics", PlatformSection, "LineChart", "Request volume, latency and error rates per project.", true),
        new("webhooks", "Webhooks", PlatformSection, "RadioTower", "Signed event deliveries to your endpoints.", true),
        new("health", "Service status", PlatformSection, "Activity", "Current service availability and last check.", false, InNav: false),
        new("account", "Account", AccountSection, "UserRound", "Profile, security, sessions and account deletion.", false, Live: false, InNav: false),
    ];

    public static DashboardTab Default => All[0];

    public static IEnumerable<DashboardTab> Nav(string section) => All.Where(tab => tab.InNav && tab.Section == section);

    public static DashboardTab? Find(string? key)
    {
        if (key is not { Length: > 0 })
        {
            return null;
        }

        var canonical = Aliases.TryGetValue(key, out var alias) ? alias : key;
        foreach (var tab in All)
        {
            if (string.Equals(tab.Key, canonical, StringComparison.Ordinal))
            {
                return tab;
            }
        }

        return null;
    }

    public static string PageUrl(string tab, string? projectId) => WithProject($"/app/{Uri.EscapeDataString(tab)}", projectId);

    public static string FragmentUrl(string tab, string? projectId) => WithProject($"/app/_/tabs/{Uri.EscapeDataString(tab)}", projectId);

    public static string NavigateUrl(string target) => $"{NavigateRoute}?{NavigateQuery}={Uri.EscapeDataString(target)}";

    public static string Title(DashboardTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return $"{tab.Label} · TerraScale Console";
    }

    public static string StreamUrl(string tab, string? projectId) => WithProject($"/app/_/stream/{Uri.EscapeDataString(tab)}", projectId);

    public const string RenderedQuery = "rendered";

    public const string DatastarQuery = "datastar";

    private static readonly FrozenSet<string> ShellQueryKeys = new[]
    {
        ProjectQuery,
        NavigationQuery,
        NavigateQuery,
        RenderedQuery,
        DatastarQuery,
        DashboardSdkFactory.BookmarkQuery,
    }.ToFrozenSet(StringComparer.Ordinal);

    public static string StreamUrl(string tab, string? projectId, IQueryCollection query) =>
        WithPageQuery(StreamUrl(tab, projectId), projectId, query);

    public static string FeedUrl(DashboardTab tab, string? projectId, IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return WithPageQuery(tab.Live ? StreamUrl(tab.Key, projectId) : FragmentUrl(tab.Key, projectId), projectId, query);
    }

    private static string WithPageQuery(string url, string? projectId, IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var builder = new System.Text.StringBuilder(url);
        var separator = projectId is { Length: > 0 } ? '&' : '?';
        foreach (var (key, values) in query)
        {
            if (key.Length > 0 && !ShellQueryKeys.Contains(key) && values.Count > 0 && values[0] is { Length: > 0 } value)
            {
                builder.Append(separator).Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
                separator = '&';
            }
        }

        return builder.ToString();
    }

    public static string ActionUrl(string tab, string action, string? projectId) =>
        WithProject($"/app/_/{Uri.EscapeDataString(tab)}/{EscapeSegments(action)}", projectId);

    private static string EscapeSegments(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static string WithProject(string path, string? projectId) =>
        projectId is { Length: > 0 } ? $"{path}?projectId={Uri.EscapeDataString(projectId)}" : path;
}
