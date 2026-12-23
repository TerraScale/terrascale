namespace TerraScale.Ui.Runtime;

public sealed record DashboardSubTab(string Key, string Label, string Icon, string Group, ReleaseStage? Stage = null);

public static class DashboardAuthSections
{
    public const string Tab = DashboardTabs.Auth;
    public const string Query = "section";
    public const string Overview = "overview";
    public const string Methods = "methods";
    public const string Social = "social";
    public const string LoginPage = "login-page";
    public const string OAuth = "oauth";
    public const string AppSignIn = "app-sign-in";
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
        new(AppSignIn, "App sign-in (OIDC)", "Fingerprint", "Access", Stage: ReleaseStage.New),
        new(Sessions, "Sessions & security", "Lock", "Access"),
        new(Features, "Feature gates", "Zap", "Controls", Stage: ReleaseStage.New),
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
