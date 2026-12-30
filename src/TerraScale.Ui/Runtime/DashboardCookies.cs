namespace TerraScale.Ui.Runtime;

public static class DashboardCookies
{
    public const string Session = "ts_session";
    public const string Bookmark = "ts_bookmark";
    public const string Project = "ts_project";
    public const string MfaChallenge = "ts_mfa";
    public const string EarlyCredentials = "ts_early";
    public const string EndedKeys = "ts_ended_keys";

    public static readonly TimeSpan MfaChallengeLifetime = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan BookmarkLifetime = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan EarlyCredentialsLifetime = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    private const string ResetPrefix = "ts_reset_next_";
    private const string MagicLinkPrefix = "ts_magic_next_";

    private static readonly TimeSpan PreferenceLifetime = TimeSpan.FromDays(180);

    public static string? Read(HttpContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Cookies.TryGetValue(name, out var value) && value is { Length: > 0 } ? value : null;
    }

    public static void SetSession(HttpContext context, string token) =>
        context.Response.Cookies.Append(Session, token, Options(context, SessionLifetime, httpOnly: true));

    public static void ClearSession(HttpContext context) =>
        context.Response.Cookies.Delete(Session, Options(context, maxAge: null, httpOnly: true));

    public static void SetBookmark(HttpContext context, string bookmark) =>
        context.Response.Cookies.Append(Bookmark, bookmark, Options(context, BookmarkLifetime, httpOnly: true));

    public static void SetBookmark(HttpContext context, string database, string bookmark) =>
        SetBookmark(context, $"{DashboardBookmarks.ScopeOf(database)}|{bookmark}");

    public static void ClearBookmark(HttpContext context) =>
        context.Response.Cookies.Delete(Bookmark, Options(context, maxAge: null, httpOnly: true));

    public static void SetProject(HttpContext context, string projectId) =>
        context.Response.Cookies.Append(Project, projectId, Options(context, PreferenceLifetime, httpOnly: true));

    public static void SetEarlyCredentials(HttpContext context, string answer) =>
        context.Response.Cookies.Append(EarlyCredentials, answer, Options(context, EarlyCredentialsLifetime, httpOnly: true, DashboardUrls.AppHome));

    public static void ClearEarlyCredentials(HttpContext context)
    {
        if (Read(context, EarlyCredentials) is not null)
        {
            context.Response.Cookies.Delete(EarlyCredentials, Options(context, maxAge: null, httpOnly: true, DashboardUrls.AppHome));
        }
    }

    public static void SetEndedKeys(HttpContext context, string answer, TimeSpan lifetime) =>
        context.Response.Cookies.Append(EndedKeys, answer, Options(context, lifetime, httpOnly: true, DashboardUrls.AppHome));

    public static void SetEmailNext(HttpContext context, Guid flow, string next, bool reset)
    {
        ArgumentNullException.ThrowIfNull(context);
        var prefix = reset ? ResetPrefix : MagicLinkPrefix;
        var options = Options(context, TimeSpan.FromMinutes(reset ? 60 : 10), httpOnly: true, reset ? DashboardUrls.ResetPassword : DashboardUrls.LoginMagic);
        foreach (var stale in context.Request.Cookies.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).SkipLast(1))
        {
            context.Response.Cookies.Delete(stale, options);
        }

        context.Response.Cookies.Append($"{prefix}{flow:N}", next, options);
    }

    public static string ResetNext(HttpContext context, Guid flow) =>
        DashboardUrls.SafeNext(Read(context, $"{ResetPrefix}{flow:N}"));

    public static string MagicLinkNext(HttpContext context, Guid flow) =>
        DashboardUrls.SafeNext(Read(context, $"{MagicLinkPrefix}{flow:N}"));

    public static void SetMfaChallenge(HttpContext context, string challengeToken) =>
        context.Response.Cookies.Append(MfaChallenge, challengeToken, Options(context, MfaChallengeLifetime, httpOnly: true, DashboardUrls.LoginMfa));

    public static void ClearMfaChallenge(HttpContext context) =>
        context.Response.Cookies.Delete(MfaChallenge, Options(context, maxAge: null, httpOnly: true, DashboardUrls.LoginMfa));

    public static void ClearProject(HttpContext context) =>
        context.Response.Cookies.Delete(Project, Options(context, maxAge: null, httpOnly: true));

    public static bool IsSecure(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.IsHttps
            || (context.RequestServices?.GetService(typeof(DashboardOptions)) is DashboardOptions options
                && options.PublicUri.AbsoluteUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    }

    public static CookieOptions MfaOptions(HttpContext context) =>
        Options(context, MfaChallengeLifetime, httpOnly: true, DashboardUrls.LoginMfa);

    private static CookieOptions Options(HttpContext context, TimeSpan? maxAge, bool httpOnly, string path = "/") =>
        new()
        {
            HttpOnly = httpOnly,
            SameSite = SameSiteMode.Lax,
            Secure = IsSecure(context),
            Path = path,
            MaxAge = maxAge,
            IsEssential = true,
        };
}
