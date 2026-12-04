using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public static class AuthHttp
{
    public const string SocialStateCookieName = "ts_social_state";

    private const string SocialStateCookiePath = "/auth/social";

    private const int MaxReturnUrlLength = 2048;

    private static readonly TimeSpan SocialStateLifetime = TimeSpan.FromMinutes(10);

    public static string RouteValue(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var value) && value?.ToString() is { } text ? text : string.Empty;

    public static string? QueryValue(HttpContext context, string key) =>
        context.Request.Query.TryGetValue(key, out var values) && values.Count == 1 && values[0] is { Length: > 0 } value
            ? value
            : null;

    public static string? BearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header["Bearer ".Length..].Trim() is { Length: > 0 } token
            ? token
            : null;
    }

    public static bool IsSafeReturnUrl(string url) =>
        url.Length is > 0 and <= MaxReturnUrlLength
        && url[0] == '/'
        && (url.Length == 1 || url[1] != '/')
        && !url.Contains('\\', StringComparison.Ordinal)
        && !url.Any(char.IsControl);

    public static void AppendSessionCookie(HttpContext context, string token) =>
        context.Response.Cookies.Append(RequestAuth.SessionCookieName, token, SessionCookieOptions(context, AuthStore.SessionLifetime));

    public static void DeleteSessionCookie(HttpContext context) =>
        context.Response.Cookies.Delete(RequestAuth.SessionCookieName, SessionCookieOptions(context, maxAge: null));

    public static void AppendSocialStateCookie(HttpContext context, string state) =>
        context.Response.Cookies.Append(SocialStateCookieName, state, SocialStateCookieOptions(context, SocialStateLifetime));

    public static void DeleteSocialStateCookie(HttpContext context) =>
        context.Response.Cookies.Delete(SocialStateCookieName, SocialStateCookieOptions(context, maxAge: null));

    public static bool SocialStateCookieMatches(HttpContext context, string state) =>
        context.Request.Cookies.TryGetValue(SocialStateCookieName, out var cookie)
        && cookie is { Length: > 0 } expected
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(state));

    public static IResult OAuthError(int statusCode, string errorCode, string description) =>
        Results.Json(new OAuthErrorResponse(errorCode, description), AuthJsonContext.Default.OAuthErrorResponse, statusCode: statusCode);

    private static CookieOptions SessionCookieOptions(HttpContext context, TimeSpan? maxAge) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            Path = "/",
            MaxAge = maxAge,
        };

    private static CookieOptions SocialStateCookieOptions(HttpContext context, TimeSpan? maxAge) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            Path = SocialStateCookiePath,
            MaxAge = maxAge,
        };
}
