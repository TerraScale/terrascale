using System.Collections.Frozen;

namespace TerraScale.Ui.Runtime;

public sealed record DashboardTab(string Key, string Label, string Section, string Icon, string Description, bool ProjectScoped, bool Live = true, bool InNav = true);

public sealed record DashboardSubTab(string Key, string Label, string Icon, string Group);

public static class DashboardAuthSections
{
    public const string Tab = "auth";
    public const string Query = "section";
    public const string Overview = "overview";
    public const string Methods = "methods";
    public const string Social = "social";
    public const string LoginPage = "login-page";
    public const string OAuth = "oauth";
    public const string Sessions = "sessions";
    public const string Features = "features";
    public const string Audit = "audit";

    public static IReadOnlyList<DashboardSubTab> All { get; } =
    [
        new(Overview, "Overview", "Layers", "Overview"),
        new(Methods, "Sign-in methods", "KeyRound", "Authentication"),
        new(Social, "Social connections", "Globe", "Authentication"),
        new(LoginPage, "Login page", "Sliders", "Authentication"),
        new(OAuth, "OAuth apps", "Shield", "Access"),
        new(Sessions, "Sessions & security", "Lock", "Access"),
        new(Features, "Feature gates", "Zap", "Controls"),
        new(Audit, "Audit log", "FileText", "Controls"),
    ];

    public static string Normalize(string? section) =>
        section is { Length: > 0 } known && All.Any(item => string.Equals(item.Key, known, StringComparison.Ordinal)) ? known : Overview;

    public static string PageUrl(string section, string? projectId)
    {
        var url = DashboardTabs.PageUrl(Tab, projectId);
        return section == Overview ? url : $"{url}{(url.Contains('?', StringComparison.Ordinal) ? '&' : '?')}{Query}={Uri.EscapeDataString(section)}";
    }
}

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
    public const string AuthSectionSignal = "_authSection";
    public const string WorkspaceSection = "Workspace";
    public const string DataSection = "Data";
    public const string BuildSection = "Build";
    public const string AccessSection = "Access";
    public const string ObserveSection = "Observe";
    public const string AccountSection = "Account";
    public const string MetricsKey = "metrics";

    private static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["analytics"] = MetricsKey,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static IReadOnlyList<string> Sections { get; } = [WorkspaceSection, DataSection, BuildSection, AccessSection, ObserveSection, AccountSection];

    public static IReadOnlyList<DashboardTab> All { get; } =
    [
        new(DefaultKey, "Overview", WorkspaceSection, "LayoutDashboard", "Traffic, resources, recent activity and connection details for the selected project.", false, Live: false),
        new(ProjectsKey, "Projects", WorkspaceSection, "FolderKanban", "Create projects, switch context and review ownership.", false, InNav: false),
        new("databases", "Databases", DataSection, "Database", "Schema, Schemaless and Hybrid collections with relationships and indexes.", true),
        new("explorer", "Document Explorer", DataSection, "Search", "Query, insert, edit and delete documents through the SDK.", true),
        new("files", "Files", DataSection, "FolderOpen", "Buckets and objects stored in TerraScale object storage.", true),
        new("apps", "Apps", BuildSection, "Rocket", "Manage hosted apps and releases.", true, Live: false),
        new("webhooks", "Webhooks", BuildSection, "RadioTower", "Signed event deliveries to your endpoints.", true),
        new(DashboardAuthSections.Tab, "Auth", AccessSection, "ShieldCheck", "Sign-in methods, hosted login page, OAuth apps, sessions, feature gates and audit.", true),
        new("keys", "API keys", AccessSection, "KeyRound", "Project API keys for SDKs and MCP clients.", true),
        new(Team, "Team & Audit", AccessSection, "Users", "Project members, roles, invites and the audit log.", true),
        new(MetricsKey, "Metrics", ObserveSection, "LineChart", "Request volume, latency and error rates per project.", true),
        new("health", "Service status", ObserveSection, "Activity", "Current service availability and last check.", false, InNav: false),
        new("billing", "Billing & Usage", AccountSection, "CreditCard", "Plans, subscription status and account usage against your plan limits.", false),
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
