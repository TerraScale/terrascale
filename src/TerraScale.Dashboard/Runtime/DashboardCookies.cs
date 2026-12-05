namespace TerraScale.Dashboard.Runtime;

public static class DashboardCookies
{
    public const string Session = "ts_session";
    public const string Bookmark = "ts_bookmark";
    public const string Project = "ts_project";

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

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
        context.Response.Cookies.Append(Bookmark, bookmark, Options(context, SessionLifetime, httpOnly: true));

    public static void SetProject(HttpContext context, string projectId) =>
        context.Response.Cookies.Append(Project, projectId, Options(context, PreferenceLifetime, httpOnly: true));

    public static void ClearProject(HttpContext context) =>
        context.Response.Cookies.Delete(Project, Options(context, maxAge: null, httpOnly: true));

    public static bool IsSecure(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.IsHttps
            || (context.RequestServices?.GetService(typeof(DashboardOptions)) is DashboardOptions options
                && options.PublicUri.AbsoluteUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    }

    private static CookieOptions Options(HttpContext context, TimeSpan? maxAge, bool httpOnly) =>
        new()
        {
            HttpOnly = httpOnly,
            SameSite = SameSiteMode.Lax,
            Secure = IsSecure(context),
            Path = "/",
            MaxAge = maxAge,
            IsEssential = true,
        };
}
