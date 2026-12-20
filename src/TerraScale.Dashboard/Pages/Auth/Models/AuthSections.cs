using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.Models;

public sealed record AuthSection(string Key, string Label, string Icon, string Description);

public static class AuthSections
{
    public const string Tab = DashboardAuthSections.Tab;
    public const string Query = DashboardAuthSections.Query;
    public const string Overview = DashboardAuthSections.Overview;
    public const string Methods = DashboardAuthSections.Methods;
    public const string Social = DashboardAuthSections.Social;
    public const string LoginPage = DashboardAuthSections.LoginPage;
    public const string OAuth = DashboardAuthSections.OAuth;
    public const string AppSignIn = DashboardAuthSections.AppSignIn;
    public const string Sessions = DashboardAuthSections.Sessions;
    public const string Features = DashboardAuthSections.Features;
    public const string Audit = DashboardAuthSections.Audit;

    public static IReadOnlyList<AuthSection> All { get; } =
        [.. DashboardAuthSections.All.Select(static sub => new AuthSection(sub.Key, sub.Label, sub.Icon, Describe(sub.Key)))];

    public static AuthSection Find(string? key)
    {
        var normalized = DashboardAuthSections.Normalize(key);
        return All.First(section => section.Key == normalized);
    }

    public static string Page(string projectId, string section, params ReadOnlySpan<(string Name, string? Value)> extra) =>
        WorkspaceExpressions.WithQuery(DashboardAuthSections.PageUrl(section, projectId), extra);

    public static string Navigate(string projectId, string section, params ReadOnlySpan<(string Name, string? Value)> extra) =>
        DashboardNav.InTab(WorkspaceExpressions.WithQuery(
            WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Tab, projectId), (Query, section == Overview ? null : section)),
            extra));

    public static string ActionUrl(string action, string projectId, string section) =>
        ConsoleActions.Url(Tab, action, projectId, (Query, section));

    private static string Describe(string key) => key switch
    {
        Overview => "How people sign in to your apps, and what to set up next.",
        Methods => "Choose how app accounts prove who they are.",
        Social => "Let people continue with an account they already have.",
        LoginPage => "Brand the hosted sign-in page and preview it before you save.",
        OAuth => "Register applications that use Sign in with TerraScale.",
        AppSignIn => "Let your own servers sign people in with an app's user directory over OpenID Connect.",
        Sessions => "Session lifetime, cookies and password rules for app accounts.",
        Features => "Turn features on for every tenant or for selected tenants.",
        Audit => "Changes to the login page, OAuth apps, app sign-in clients and feature gates.",
        _ => string.Empty,
    };
}
