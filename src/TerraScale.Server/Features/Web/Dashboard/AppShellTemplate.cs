using System.Globalization;
using System.Text;
using TerraScale.Server.Features.Web.Dashboard.Projects;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Dashboard;

public sealed record DashboardTab(string Key, string Label, string Action);

public static class AppShellTemplate
{
    public const string DefaultTab = "projects";
    public const string LoginRedirect = "/login?next=%2Fapp";
    public const string LazyTabAction = "@get('/app/_/' + $activeTab + '?projectId=' + $activeProjectId)";

    public static IReadOnlyList<DashboardTab> Tabs { get; } =
    [
        new("projects", "Projects", "@get('/app/_/projects?projectId=' + $activeProjectId)"),
        new("databases", "Databases & Schema", "@get('/app/_/databases?projectId=' + $activeProjectId)"),
        new("explorer", "Document Explorer", "@get('/app/_/explorer?projectId=' + $activeProjectId)"),
        new("files", "Files", "@get('/app/_/files?projectId=' + $activeProjectId)"),
        new("keys", "API Keys & OAuth", "@get('/app/_/keys?projectId=' + $activeProjectId)"),
        new("billing", "Billing & Usage", "@get('/app/_/billing?projectId=' + $activeProjectId)"),
        new("health", "Discovery & Health", "@get('/app/_/health')"),
    ];

    public static string ResolveTab(string requested)
    {
        for (var i = 0; i < Tabs.Count; i++)
        {
            if (Tabs[i].Key == requested)
            {
                return requested;
            }
        }

        return DefaultTab;
    }

    public static IResult RedirectStream(string url) =>
        DatastarSse.Stream((sse, cancellationToken) => DatastarSse.RedirectAsync(sse, url, cancellationToken));

    public static IResult ToastStream(string kind, string message) =>
        DatastarSse.Stream((sse, cancellationToken) => DatastarSse.PatchToastAsync(sse, kind, message, cancellationToken));

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Render(
        AuthenticatedUser user,
        IReadOnlyList<ProjectInfo> projects,
        string activeProjectId,
        string initialTab,
        ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(config);
        var signals = WebHtml.Enc(
            $"{{activeTab: {WebHtml.JsString(initialTab)}, activeProjectId: {WebHtml.JsString(activeProjectId)}}}");
        var body = $"""
            <div class="app-shell" data-signals="{signals}">
            <aside class="sidebar">
            <a href="/" class="sidebar-brand"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
            {ProjectsTemplates.RenderProjectPicker(projects, activeProjectId)}
            {RenderNav(initialTab)}
            {RenderFooter(user, config)}
            </aside>
            {RenderInitialWorkspace(projects, activeProjectId, initialTab)}
            </div>
            <div id="toast-region" class="toast-region" aria-live="polite"></div>
            """;
        return WebHtml.RenderPage("TerraScale Dashboard", body);
    }

    public static string RenderErrorPage(string message)
    {
        var body = $"""
            <div class="auth-shell">
            <div class="auth-card stack">
            <a href="/" class="auth-brand"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
            <div class="alert alert-error"><span>{WebHtml.Enc(message)}</span></div>
            <a class="btn btn-secondary btn-block" href="/app">Try again</a>
            </div>
            </div>
            """;
        return WebHtml.RenderPage("TerraScale Dashboard", body);
    }

    private static string RenderNav(string initialTab)
    {
        var builder = new StringBuilder();
        builder.Append("<nav class=\"sidebar-nav\" aria-label=\"Dashboard\">");
        builder.Append("<div class=\"sidebar-section\">Workspace</div>");
        for (var i = 0; i < Tabs.Count; i++)
        {
            var tab = Tabs[i];
            if (tab.Key == "billing")
            {
                builder.Append("<div class=\"sidebar-section\">Platform</div>");
            }

            var activeClass = tab.Key == initialTab ? " active" : string.Empty;
            var activeExpression = WebHtml.Enc($"$activeTab === {WebHtml.JsString(tab.Key)}");
            builder.Append(CultureInfo.InvariantCulture, $"<button type=\"button\" class=\"nav-item{activeClass}\"");
            builder.Append(CultureInfo.InvariantCulture, $" data-class:active=\"{activeExpression}\"");
            builder.Append(CultureInfo.InvariantCulture, $" data-on:click=\"{WebHtml.Enc(tab.Action)}\">");
            builder.Append(WebHtml.Enc(tab.Label));
            builder.Append("</button>");
        }

        builder.Append("</nav>");
        return builder.ToString();
    }

    private static string RenderFooter(AuthenticatedUser user, ServerConfig config) => $"""
        <div class="sidebar-footer">
        <div class="user-chip">
        <span class="avatar" aria-hidden="true">{WebHtml.Enc(Initials(user))}</span>
        <div class="user-meta"><strong class="truncate">{WebHtml.Enc(user.Name)}</strong><span>{WebHtml.Enc(user.Email)}</span></div>
        </div>
        <button type="button" class="btn btn-ghost btn-sm btn-block" data-on:click="@post('/app/_/logout')">Sign out</button>
        <span class="badge badge-muted mono">{WebHtml.Enc(config.Region)} · {WebHtml.Enc(config.Node)}</span>
        </div>
        """;

    private static string RenderInitialWorkspace(IReadOnlyList<ProjectInfo> projects, string activeProjectId, string initialTab) =>
        initialTab == DefaultTab
            ? ProjectsTemplates.RenderWorkspace(projects, activeProjectId)
            : $"""
                <main id="workspace-main" class="workspace" data-init="{WebHtml.Enc(LazyTabAction)}">
                <header class="workspace-header"><h1 class="workspace-title">Loading…</h1></header>
                <div class="workspace-body"><div class="empty-state"><h3>Loading workspace</h3><p>Fetching the latest data for this view.</p></div></div>
                </main>
                """;

    private static string Initials(AuthenticatedUser user)
    {
        var source = user.Name.Trim().Length > 0 ? user.Name.Trim() : user.Email.Trim();
        if (source.Length == 0)
        {
            return "?";
        }

        var parts = source.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var initials = parts.Length > 1
            ? string.Concat(parts[0][..1], parts[^1][..1])
            : source[..1];
        return initials.ToUpperInvariant();
    }
}
