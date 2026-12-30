using System.Collections.Frozen;

namespace TerraScale.Ui.Runtime;

public sealed record DashboardTab(string Key, string Label, string Section, string Icon, string Description, bool ProjectScoped, bool Live = true, bool InNav = true, string? Parent = null, ReleaseStage? Stage = null)
{
    public string NavKey => Parent ?? Key;
}

public static class DashboardTabs
{
    public const string DefaultKey = "overview";
    public const string ProjectsKey = "projects";
    public const string ConnectAnchor = "#overview-connect";
    public const string Auth = "auth";
    public const string Team = "team";
    public const string Audit = "audit";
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
    public const string SetupSignal = "_setupOpen";
    public const string LoadingSignal = "_tabLoading";
    public const string RefineSignal = "_tabRefine";
    public const string FailedSignal = "_tabFailed";
    public const string DialogSignal = "_modalOpen";
    public const string MainId = "ts-main";
    public const string MainSelector = "#ts-main";
    public const string LeavingMainId = "ts-main-leaving";
    public const string LeavingMainSelector = "#ts-main-leaving";
    public const string LinkId = "ts-tab-link";
    public const string LinkSelector = "#ts-tab-link";
    public const string NavigateRoute = "/app/_/navigate";
    public const string NavigateQuery = "to";
    public const string ShellQuery = "shell";
    public const string NavigationQuery = "nav";
    public const string ProjectQuery = "projectId";
    public const string WorkspaceSection = "Workspace";
    public const string DataSection = "Data";
    public const string BuildSection = "Build";
    public const string AccessSection = "Access";
    public const string ObserveSection = "Observe";
    public const string AccountSection = "Account";
    public const string MetricsKey = "metrics";
    public const string UsageKey = "usage";
    public const string BillingKey = "billing";
    public const string AdminKey = "admin";
    public const string ConsoleSignInKey = "signin";
    public const string DatabasesKey = "databases";
    public const string QueuesKey = "queues";
    public const string ChannelsKey = "channels";
    public const string SetupKey = "setup";

    private static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["analytics"] = MetricsKey,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> Sections { get; } = [WorkspaceSection, DataSection, BuildSection, AccessSection, ObserveSection, AccountSection];

    public static IReadOnlyList<DashboardTab> All { get; } =
    [
        new(DefaultKey, "Overview", WorkspaceSection, "LayoutDashboard", "Traffic, resources, recent activity and connection details for the selected project.", false, Live: false),
        new(ProjectsKey, "Projects", WorkspaceSection, "FolderKanban", "Create projects, switch context and review ownership.", false, InNav: false),
        new(DatabasesKey, "Databases", DataSection, "Database", "Schema, Schemaless and Hybrid collections with relationships and indexes.", true),
        new("explorer", "Documents", DataSection, "Search", "Query, insert, edit and delete documents in a database.", true, InNav: false, Parent: DatabasesKey),
        new("files", "Files", DataSection, "FolderOpen", "Buckets and objects stored in TerraScale object storage.", true),
        new(QueuesKey, "Queues", DataSection, "Send", "Durable background queues, dead letters, latency and throughput metrics.", true, Stage: ReleaseStage.New),
        new(ChannelsKey, "Channels", DataSection, "RadioTower", "Realtime WebSocket channels, presence, traffic and errors.", true, Stage: ReleaseStage.New),
        new("functions", "Functions", BuildSection, "Zap", "Write, test, deploy and call JavaScript functions that run next to your data.", true, Live: false, Stage: ReleaseStage.Alpha),
        new("apps", "Apps", BuildSection, "Rocket", "Deploy WebAssembly apps in any language, with metrics, errors, logs and traces.", true, Live: false, Stage: ReleaseStage.Alpha),
        new("containers", "Containers", BuildSection, "Server", "Inspect container usage and manage releases for approved services as the project owner.", true, Live: false, Stage: ReleaseStage.Alpha),
        new("webhooks", "Webhooks", DataSection, "RadioTower", "Signed event deliveries to your endpoints when data changes.", true),
        new(Auth, "Auth", AccessSection, "ShieldCheck", "Sign-in methods, hosted login page, OAuth apps, sessions, feature gates and audit.", true),
        new("keys", "API keys", AccessSection, "KeyRound", "Project API keys for SDKs and MCP clients.", true),
        new(Team, "Team", AccessSection, "Users", "Project members, roles, invites and access controls.", true),
        new(Audit, "Audit log", AccessSection, "ScrollText", "Chronological security timeline of project changes, actors and targets.", true),
        new(MetricsKey, "Metrics", ObserveSection, "LineChart", "Request volume, latency and error rates per project.", true),
        new(UsageKey, "Usage", ObserveSection, "Gauge", "Account and project consumption, trends, quotas, and spending guardrails.", false),
        new("health", "Service status", ObserveSection, "Activity", "Current service availability and last check.", false),
        new("account", "Account", AccountSection, "UserRound", "Profile, security, sessions and account deletion.", false, Live: false),
        new(BillingKey, "Billing", AccountSection, "CreditCard", "Subscription, payment rails, invoices, plans, and workload estimator.", false),
        new(SetupKey, "Get started", WorkspaceSection, "Sparkles", "Choose a plan, then create your first project and database.", false, Live: false, InNav: false),
        new(AdminKey, "Admin", AccountSection, "Sliders", "Manage platform feature gates and account overrides.", false, Live: false),
        new(ConsoleSignInKey, "Console sign-in", AccountSection, "LockKeyhole", "Sign-in methods and branding for the TerraScale console sign-in page.", false, Live: false, InNav: false),
    ];

    public static DashboardTab Default => All[0];

    public static IEnumerable<DashboardTab> Nav(string section) => All.Where(tab => tab.InNav && tab.Section == section);

    public static IReadOnlyList<string> NavKeys(string navKey) =>
        [navKey, .. All.Where(tab => string.Equals(tab.Parent, navKey, StringComparison.Ordinal)).Select(static tab => tab.Key)];

    public static DashboardTab? Find(string? key)
    {
        if (key is not { Length: > 0 })
        {
            return null;
        }

        var canonical = Aliases.TryGetValue(key, out var alias) ? alias : key;
        foreach (var tab in All)
        {
            if (string.Equals(tab.Key, canonical, StringComparison.OrdinalIgnoreCase))
            {
                return tab;
            }
        }

        return null;
    }

    public static string PageUrl(string tab, string? projectId) => WithProject($"/app/{Uri.EscapeDataString(tab)}", projectId);

    public static string FragmentUrl(string tab, string? projectId) => WithProject($"/app/_/tabs/{Uri.EscapeDataString(tab)}", projectId);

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
        ShellQuery,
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
