using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.Models;

public sealed record AuthTabModel(
    string ProjectId,
    string ProjectName,
    AuthSection Section,
    bool CanManage,
    LoginPageSettings? Page,
    DashboardError? PageError)
{
    public const string LoginPageForm = "login-page-form";
    public const string MethodsForm = "auth-methods-form";
    public const string PreviewFrame = "auth-login-preview";
    public const string PreviewRoute = "/app/_/auth/preview";
    public const string PreviewAppNameQuery = "appName";
    public const string PreviewMethodsQuery = "methods";
    public const string PreviewConsoleQuery = "console";
    public const string ConsoleTab = DashboardTabs.ConsoleSignInKey;
    public const int PreviewViewportWidth = 820;
    public const int PreviewViewportHeight = 760;

    public IReadOnlyList<HostedAppInfo> Apps { get; init; } = [];

    public bool Console { get; init; }

    public bool IsPlatform { get; init; }

    public bool ConfiguresConsole => Console || IsPlatform;

    public string TabKey => Console ? ConsoleTab : AuthSections.Tab;

    public string? FormProjectId => Console ? null : ProjectId;

    public DashboardError? AppsError { get; init; }

    public bool CanEdit => CanManage && Page is not null;

    public string CountOrState(int? count) =>
        count is { } value ? DashboardFormat.Count(value) : CanManage ? "Unavailable" : "Admins only";

    public FeatureGatesModel? Gates { get; init; }

    public KeysTabModel? OAuth { get; init; }

    public int? OAuthCount { get; init; }

    public AppSignInModel? AppSignIn { get; init; }

    public int? GateCount { get; init; }

    public IReadOnlyList<AuditLogEntry> Audit { get; init; } = [];

    public DashboardError? AuditError { get; init; }

    public AuthBranding Branding => Page is { } page ? PlatformLoginPage.ToBranding(page.Branding) : AuthBranding.Customer;

    public AuthMethods Methods => Page is { } page ? PlatformLoginPage.ToMethods(page.Methods) : AuthMethods.Customer;

    public IReadOnlyList<string> Available => Page?.AvailableMethods ?? [AuthMethods.PasswordKey];

    public bool IsAvailable(string method) => Available.Contains(method, StringComparer.Ordinal);

    public string SampleAppName => ConfiguresConsole ? "TerraScale" : Apps.Count > 0 ? Apps[0].Name : ProjectName;

    public string Link(string section) =>
        Console ? ConsoleLink(section) : AuthSections.Page(ProjectId, section);

    public string Action(string action) =>
        Console ? ConsoleActions.Url(ConsoleTab, action, null, (AuthSections.Query, Section.Key)) : AuthSections.ActionUrl(action, ProjectId, Section.Key);

    public string Busy(string action) => DashboardBusy.Signal(TabKey, FormProjectId ?? TabKey, Section.Key, action);

    public static string ConsoleLink(string section) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(ConsoleTab, null), (AuthSections.Query, section));

    public string PreviewMethods => string.Join(',', Methods.EnabledKeys());

    public string PreviewUrl(AuthBranding branding)
    {
        ArgumentNullException.ThrowIfNull(branding);
        return WorkspaceExpressions.WithQuery(
            PreviewRoute,
            (DashboardTabs.ProjectQuery, FormProjectId),
            (PreviewAppNameQuery, SampleAppName),
            (PreviewMethodsQuery, PreviewMethods),
            (PreviewConsoleQuery, ConfiguresConsole ? "1" : null),
            ("brandName", branding.BrandName),
            ("logoUrl", branding.LogoUrl),
            ("accent", branding.Accent),
            ("theme", branding.Theme),
            ("layout", branding.Layout),
            ("heading", branding.Heading),
            ("subtitle", branding.Subtitle),
            ("asideTitle", branding.AsideTitle),
            ("asideBody", branding.AsideBody),
            ("termsUrl", branding.TermsUrl),
            ("privacyUrl", branding.PrivacyUrl));
    }

    public static string SignInUrl(HostedAppInfo app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Url.TrimEnd('/') + "/_auth/login";
    }
}
