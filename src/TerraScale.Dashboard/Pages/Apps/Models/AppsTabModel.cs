using TerraScale.Dashboard.Pages.Admin.Models;
using System.Text;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public enum AppSection
{
    Overview,
    Releases,
    Traffic,
    Issues,
    Logs,
    Traces,
    Analytics,
    Routes,
    Triggers,
    Secrets,
    Assets,
    Settings,
}

public sealed record AppSectionGroup(string Label, IReadOnlyList<AppSection> Sections);

public enum AppsListPanel
{
    Apps,
    Issues,
    Bundles,
    Registry,
}

public static class AppsRoutes
{
    public const string Tab = "apps";
    public const string AppQuery = "app";
    public const string SectionQuery = "section";
    public const string PanelQuery = "panel";
    public const string VersionQuery = "version";
    public const string TenantQuery = "tenant";
    public const string RollbackAction = "rollback";
    public const string DeleteAction = "delete";
    public const string PreviewPromoteAction = "preview-promote";
    public const string PreviewDeleteAction = "preview-delete";
    public const string RolloutStartAction = "rollout-start";
    public const string RolloutUpdateAction = "rollout-update";
    public const string RolloutFinishAction = "rollout-finish";
    public const string RolloutAbortAction = "rollout-abort";
    public const string AutoRollbackSetAction = "auto-rollback-set";
    public const string AutoRollbackDisableAction = "auto-rollback-disable";
    public const string PinSetAction = "pin-set";
    public const string PinDeleteAction = "pin-delete";
    public const string NamePattern = @"[a-z](?:[a-z0-9\-]{0,30}[a-z0-9])?";
    public const string NameRule = "Use 1–32 lowercase letters, digits or hyphens. Begin with a letter and end with a letter or digit.";
    public const string LegacyDocsUrl = DashboardUrls.Docs + "/apps";

    public static IReadOnlyList<AppSection> Sections { get; } =
    [
        AppSection.Overview,
        AppSection.Releases,
        AppSection.Traffic,
        AppSection.Issues,
        AppSection.Logs,
        AppSection.Traces,
        AppSection.Analytics,
        AppSection.Routes,
        AppSection.Triggers,
        AppSection.Secrets,
        AppSection.Assets,
        AppSection.Settings,
    ];

    public static IReadOnlyList<AppSectionGroup> SectionGroups { get; } =
    [
        new("App", [AppSection.Overview, AppSection.Releases]),
        new("Observe", [AppSection.Traffic, AppSection.Issues, AppSection.Logs, AppSection.Traces, AppSection.Analytics]),
        new("Configure", [AppSection.Routes, AppSection.Triggers, AppSection.Secrets, AppSection.Assets, AppSection.Settings]),
    ];

    public static IReadOnlyList<AppsListPanel> ListPanels { get; } =
    [
        AppsListPanel.Apps,
        AppsListPanel.Issues,
        AppsListPanel.Bundles,
        AppsListPanel.Registry,
    ];

    public static string SectionKey(AppSection section) => section switch
    {
        AppSection.Overview => "overview",
        AppSection.Releases => "releases",
        AppSection.Traffic => "traffic",
        AppSection.Issues => "issues",
        AppSection.Logs => "logs",
        AppSection.Traces => "traces",
        AppSection.Analytics => "analytics",
        AppSection.Routes => "routes",
        AppSection.Triggers => "triggers",
        AppSection.Secrets => "secrets",
        AppSection.Assets => "assets",
        AppSection.Settings => "settings",
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    public static string SectionLabel(AppSection section) => section switch
    {
        AppSection.Overview => "Overview",
        AppSection.Releases => "Releases",
        AppSection.Traffic => "Traffic",
        AppSection.Issues => "Issues",
        AppSection.Logs => "Logs",
        AppSection.Traces => "Traces",
        AppSection.Analytics => "Analytics",
        AppSection.Routes => "Routes",
        AppSection.Triggers => "Triggers",
        AppSection.Secrets => "Secrets",
        AppSection.Assets => "Assets",
        AppSection.Settings => "Settings",
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    public static string SectionIcon(AppSection section) => section switch
    {
        AppSection.Overview => "LayoutDashboard",
        AppSection.Releases => "Layers",
        AppSection.Traffic => "LineChart",
        AppSection.Issues => "AlertCircle",
        AppSection.Logs => "ScrollText",
        AppSection.Traces => "Activity",
        AppSection.Analytics => "LineChart",
        AppSection.Routes => "Link",
        AppSection.Triggers => "Zap",
        AppSection.Secrets => "KeyRound",
        AppSection.Assets => "FolderOpen",
        AppSection.Settings => "Settings",
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    public static AppSection ParseSection(string? value)
    {
        foreach (var section in Sections)
        {
            if (string.Equals(SectionKey(section), value, StringComparison.OrdinalIgnoreCase))
            {
                return section;
            }
        }

        return AppSection.Overview;
    }

    public static string PanelKey(AppsListPanel panel) => panel switch
    {
        AppsListPanel.Apps => "apps",
        AppsListPanel.Issues => "issues",
        AppsListPanel.Bundles => "bundles",
        AppsListPanel.Registry => "registry",
        _ => throw new ArgumentOutOfRangeException(nameof(panel)),
    };

    public static string PanelLabel(AppsListPanel panel) => panel switch
    {
        AppsListPanel.Apps => "Apps",
        AppsListPanel.Issues => "New issues",
        AppsListPanel.Bundles => "Shared assets",
        AppsListPanel.Registry => "App registry",
        _ => throw new ArgumentOutOfRangeException(nameof(panel)),
    };

    public static AppsListPanel ParsePanel(string? value)
    {
        foreach (var panel in ListPanels)
        {
            if (string.Equals(PanelKey(panel), value, StringComparison.OrdinalIgnoreCase))
            {
                return panel;
            }
        }

        return AppsListPanel.Apps;
    }

    public static bool IsValidName(string? name) =>
        name is { Length: >= 1 and <= 32 }
        && char.IsAsciiLetterLower(name[0])
        && name[^1] != '-'
        && name.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static bool IsValidVersion(string? version) =>
        version is { Length: 64 }
        && version.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    public static string ListUrl(string projectId, AppsListPanel panel = AppsListPanel.Apps)
    {
        var baseUrl = DashboardTabs.PageUrl(Tab, projectId);
        return panel == AppsListPanel.Apps
            ? baseUrl
            : AppendQuery(baseUrl, PanelQuery, PanelKey(panel));
    }

    public static string ListFragmentUrl(string projectId, AppsListPanel panel = AppsListPanel.Apps)
    {
        var baseUrl = DashboardTabs.FragmentUrl(Tab, projectId);
        return panel == AppsListPanel.Apps
            ? baseUrl
            : AppendQuery(baseUrl, PanelQuery, PanelKey(panel));
    }

    public static string AppUrl(
        string projectId,
        string app,
        AppSection section = AppSection.Overview,
        params ReadOnlySpan<(string Name, string? Value)> extra)
    {
        var url = new StringBuilder(DashboardTabs.PageUrl(Tab, projectId));
        Append(url, AppQuery, app);
        if (section != AppSection.Overview)
        {
            Append(url, SectionQuery, SectionKey(section));
        }

        foreach (var (name, value) in extra)
        {
            if (value is { Length: > 0 })
            {
                Append(url, name, value);
            }
        }

        return url.ToString();
    }

    public static string FragmentUrl(
        string projectId,
        string? app,
        AppSection section = AppSection.Overview,
        AppsListPanel panel = AppsListPanel.Apps,
        params ReadOnlySpan<(string Name, string? Value)> extra)
    {
        var url = new StringBuilder(DashboardTabs.FragmentUrl(Tab, projectId));
        if (app is { Length: > 0 } && IsValidName(app))
        {
            Append(url, AppQuery, app);
            if (section != AppSection.Overview)
            {
                Append(url, SectionQuery, SectionKey(section));
            }
        }
        else if (panel != AppsListPanel.Apps)
        {
            Append(url, PanelQuery, PanelKey(panel));
        }

        foreach (var (name, value) in extra)
        {
            if (value is { Length: > 0 })
            {
                Append(url, name, value);
            }
        }

        return url.ToString();
    }

    public static string ActionUrl(string projectId, string action) =>
        DashboardTabs.ActionUrl(Tab, action, projectId);

    private static string AppendQuery(string url, string name, string value)
    {
        var builder = new StringBuilder(url);
        Append(builder, name, value);
        return builder.ToString();
    }

    private static void Append(StringBuilder url, string name, string value) =>
        url.Append(url.ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?')
            .Append(Uri.EscapeDataString(name))
            .Append('=')
            .Append(Uri.EscapeDataString(value));
}

public sealed record AppsTabModel(
    string ProjectId,
    IReadOnlyList<HostedReleaseAppInfo> Apps,
    bool CanManage,
    DateTimeOffset Now,
    AppsListPanel Panel = AppsListPanel.Apps,
    AppSectionRender? PanelRender = null,
    DashboardError? Error = null,
    bool HasPanelProvider = false,
    AppsFleetViewData? Fleet = null)
{
    internal bool IsOwner { get; init; }

    internal IReadOnlyList<AdminAppSuspension> Suspensions { get; init; } = [];

    internal DashboardUser? Viewer { get; init; }

    public const string Tab = AppsRoutes.Tab;

    public string PageUrl => Fleet is { } fleet && Panel == AppsListPanel.Apps
        ? AppsFleetRoutes.ListUrl(ProjectId, Panel, fleet.Range, fleet.Sort, fleet.Descending, fleet.Query)
        : AppsRoutes.ListUrl(ProjectId, Panel);

    public string RefreshUrl => Fleet is { } fleet && Panel == AppsListPanel.Apps
        ? AppsFleetRoutes.FragmentUrl(ProjectId, Panel, fleet.Range, fleet.Sort, fleet.Descending, fleet.Query)
        : AppsRoutes.ListFragmentUrl(ProjectId, Panel);

    public int TotalReleases => Apps.Sum(static app => app.Releases.Count);

    public int ActiveDeployments => Fleet is { } fleet
        ? fleet.AllRows.Count(static row => !row.NeedsRedeploy && row.Version.Length > 0)
        : Apps.Count(static app => !app.NeedsRedeploy && app.Version.Length > 0);

    public int LegacyCount => Fleet is { } fleet
        ? fleet.AllRows.Count(static row => row.NeedsRedeploy)
        : Apps.Count(static app => app.NeedsRedeploy);

    public DateTimeOffset? LatestUpdatedAt => Fleet is { AllRows.Count: > 0 } fleet
        ? fleet.AllRows.Max(static row => row.LastDeploy)
        : Apps.Count > 0 ? Apps.Max(static app => app.UpdatedAt) : null;

    public static HostedReleaseInfo? ActiveRelease(HostedReleaseAppInfo app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Releases.FirstOrDefault(release => string.Equals(release.Version, app.Version, StringComparison.Ordinal));
    }

    public static DocsCodeTab[] FirstAppTabs(string projectId) =>
    [
        new(
            "Go",
            "bash",
            $"""
            ts app new my-app --template go-web
            cd my-app
            ts app dev
            TS_PROJECT_ID={projectId} ts app deploy
            """),
        new(
            "TypeScript",
            "bash",
            $"""
            ts app new my-app --template ts-web
            cd my-app
            ts app dev
            TS_PROJECT_ID={projectId} ts app deploy
            """),
        new(
            "Rust",
            "bash",
            $"""
            ts app new my-app --template rust-api
            cd my-app
            ts app dev
            TS_PROJECT_ID={projectId} ts app deploy
            """),
    ];

    public static DocsCodeTab[] LocalOnlyTabs() =>
    [
        new(
            "Go",
            "bash",
            """
            ts app new my-app --template go-web
            cd my-app
            ts app dev
            """),
        new(
            "TypeScript",
            "bash",
            """
            ts app new my-app --template ts-web
            cd my-app
            ts app dev
            """),
        new(
            "Rust",
            "bash",
            """
            ts app new my-app --template rust-api
            cd my-app
            ts app dev
            """),
    ];
}
