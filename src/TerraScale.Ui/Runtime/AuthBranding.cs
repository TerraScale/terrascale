using System.Text.Json.Serialization;

namespace TerraScale.Ui.Runtime;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthBranding(
    string BrandName,
    string LogoUrl,
    string Accent,
    string Theme,
    string Layout,
    string Heading,
    string Subtitle,
    string AsideTitle,
    string AsideBody,
    string TermsUrl,
    string PrivacyUrl)
{
    public const string BrowserTheme = "system";
    public const string SplitLayout = "split";
    public const string CenteredLayout = "centered";
    public const int MaxBrandName = 60;
    public const int MaxHeading = 80;
    public const int MaxSubtitle = 160;
    public const int MaxAsideTitle = 80;
    public const int MaxAsideBody = 280;
    public const int MaxUrl = 2048;

    public static IReadOnlyList<string> Accents { get; } = ["blue", "sky", "teal", "emerald", "slate"];

    private static readonly IReadOnlyList<string> LegacyAccents = ["indigo", "amber", "rose"];

    public static IReadOnlyList<string> Themes { get; } = [BrowserTheme, "dark", "light"];

    public static IReadOnlyList<string> Layouts { get; } = [SplitLayout, CenteredLayout];

    public static AuthBranding Platform { get; } = new(
        "TerraScale",
        string.Empty,
        "blue",
        "dark",
        CenteredLayout,
        "Sign in to TerraScale",
        "Welcome back. Sign in to continue.",
        "Keep your data close to your users.",
        "Deploy your database in São Paulo, Frankfurt, or the San Francisco Bay Area.",
        string.Empty,
        string.Empty);

    public static AuthBranding Customer { get; } = new(
        string.Empty,
        string.Empty,
        "blue",
        BrowserTheme,
        CenteredLayout,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty);

    [JsonIgnore]
    public bool Split => Layout == SplitLayout;

    [JsonIgnore]
    public bool HasLogo => LogoUrl.Length > 0;

    public string NameOr(string fallback) => BrandName.Length > 0 ? BrandName : fallback;

    public string HeadingOr(string fallback) => Heading.Length > 0 ? Heading : fallback;

    public AuthBranding Normalized() => this with
    {
        BrandName = (BrandName ?? string.Empty).Trim(),
        LogoUrl = (LogoUrl ?? string.Empty).Trim(),
        Accent = CanonicalAccent(Accent),
        Theme = (Theme ?? string.Empty).Trim(),
        Layout = (Layout ?? string.Empty).Trim(),
        Heading = (Heading ?? string.Empty).Trim(),
        Subtitle = (Subtitle ?? string.Empty).Trim(),
        AsideTitle = (AsideTitle ?? string.Empty).Trim(),
        AsideBody = (AsideBody ?? string.Empty).Trim(),
        TermsUrl = (TermsUrl ?? string.Empty).Trim(),
        PrivacyUrl = (PrivacyUrl ?? string.Empty).Trim(),
    };

    public string? Problem()
    {
        if (Text(BrandName, MaxBrandName, "Brand name") is { } brand) { return brand; }
        if (Url(LogoUrl, "Logo URL") is { } logo) { return logo; }
        if (!Accents.Contains(Accent, StringComparer.Ordinal) && !LegacyAccents.Contains(Accent, StringComparer.Ordinal)) { return $"Accent must be one of: {string.Join(", ", Accents)}."; }
        if (!Themes.Contains(Theme, StringComparer.Ordinal)) { return $"Theme must be one of: {string.Join(", ", Themes)}."; }
        if (!Layouts.Contains(Layout, StringComparer.Ordinal)) { return $"Layout must be one of: {string.Join(", ", Layouts)}."; }
        if (Text(Heading, MaxHeading, "Heading") is { } heading) { return heading; }
        if (Text(Subtitle, MaxSubtitle, "Subtitle") is { } subtitle) { return subtitle; }
        if (Text(AsideTitle, MaxAsideTitle, "Side panel title") is { } asideTitle) { return asideTitle; }
        if (Text(AsideBody, MaxAsideBody, "Side panel text") is { } asideBody) { return asideBody; }
        if (Url(TermsUrl, "Terms URL") is { } terms) { return terms; }
        return Url(PrivacyUrl, "Privacy URL");
    }

    public static bool IsHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0
        && uri.Host.Length > 0;

    private static string CanonicalAccent(string? accent)
    {
        var trimmed = (accent ?? string.Empty).Trim();
        return trimmed switch
        {
            "indigo" => "blue",
            "amber" => "slate",
            "rose" => "slate",
            _ => trimmed,
        };
    }

    private static string? Text(string value, int max, string label) =>
        value.Length > max ? $"{label} must be at most {max} characters."
        : value.Any(char.IsControl) ? $"{label} must be a single line of plain text."
        : null;

    private static string? Url(string value, string label) =>
        value.Length == 0 ? null
        : value.Length > MaxUrl ? $"{label} must be at most {MaxUrl} characters."
        : IsHttpsUrl(value) ? null
        : $"{label} must be an absolute https:// URL.";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthMethods(bool Password, bool EmailCode, bool MagicLink, bool Passkey, bool Google, bool GitHub)
{
    public const string PasswordKey = "password";
    public const string EmailCodeKey = "email_code";
    public const string MagicLinkKey = "magic_link";
    public const string PasskeyKey = "passkey";
    public const string GoogleKey = "google";
    public const string GitHubKey = "github";

    public static IReadOnlyList<string> All { get; } = [PasswordKey, EmailCodeKey, MagicLinkKey, PasskeyKey, GoogleKey, GitHubKey];

    public static IReadOnlyList<string> Social { get; } = [GoogleKey, GitHubKey];

    public static AuthMethods Platform { get; } = new(true, true, true, true, true, true);

    public static AuthMethods Customer { get; } = new(true, false, false, false, false, false);

    public bool Enabled(string key) => key switch
    {
        PasswordKey => Password,
        EmailCodeKey => EmailCode,
        MagicLinkKey => MagicLink,
        PasskeyKey => Passkey,
        GoogleKey => Google,
        GitHubKey => GitHub,
        _ => false,
    };

    public IReadOnlyList<string> EnabledKeys() => [.. All.Where(Enabled)];

    public static AuthMethods FromKeys(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var set = keys.ToHashSet(StringComparer.Ordinal);
        return new AuthMethods(
            set.Contains(PasswordKey),
            set.Contains(EmailCodeKey),
            set.Contains(MagicLinkKey),
            set.Contains(PasskeyKey),
            set.Contains(GoogleKey),
            set.Contains(GitHubKey));
    }

    public static string Label(string key) => key switch
    {
        PasswordKey => "Email and password",
        EmailCodeKey => "Email code",
        MagicLinkKey => "Sign-in link",
        PasskeyKey => "Passkey",
        GoogleKey => "Google",
        GitHubKey => "GitHub",
        _ => key,
    };

    public static string Describe(string key) => key switch
    {
        PasswordKey => "Users sign in with their email address and a password of at least 12 characters.",
        EmailCodeKey => "A single-use 6-digit code is emailed to the user and expires after 30 minutes.",
        MagicLinkKey => "A single-use link is emailed to the user and expires after 10 minutes.",
        PasskeyKey => "Users sign in with a WebAuthn passkey stored on their device or password manager.",
        GoogleKey => "Users continue with their Google account.",
        GitHubKey => "Users continue with their GitHub account.",
        _ => string.Empty,
    };

    public static string Icon(string key) => key switch
    {
        PasswordKey => "LockKeyhole",
        EmailCodeKey => "Mail",
        MagicLinkKey => "Link",
        PasskeyKey => "Fingerprint",
        GoogleKey => "Globe",
        GitHubKey => "Code",
        _ => "ShieldCheck",
    };
}
