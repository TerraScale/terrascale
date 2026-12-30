using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public static class AuthHttp
{
    public const string SocialStateCookieName = "ts_social_state";

    private const string SocialStateCookiePath = "/auth/social";

    private sealed class IssuedSessionCookie;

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

    public static Guid? ConsoleEmailFlow(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.RequestServices.GetService<DashboardOptions>()?.IsConsoleInternal(context) == true
            && Guid.TryParseExact(context.Request.Headers[DashboardSdkFactory.EmailFlowHeader].ToString(), "N", out var id)
                ? id
                : null;
    }

    public static SignInClient SignInClientOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var fromConsole = context.RequestServices.GetService<DashboardOptions>()?.IsConsoleInternal(context) == true
            ? SignInClient.Decode(context.Request.Headers[SignInClient.Header].ToString())
            : null;
        return fromConsole ?? SignInClient.FromBrowser(context);
    }

    public static bool IsSafeReturnUrl(string url) =>
        url.Length is > 0 and <= MaxReturnUrlLength
        && url[0] == '/'
        && (url.Length == 1 || url[1] != '/')
        && !url.Contains('\\', StringComparison.Ordinal)
        && !url.Any(char.IsControl);

    public static void AppendSessionCookie(HttpContext context, string token)
    {
        context.Response.Cookies.Append(RequestAuth.SessionCookieName, token, SessionCookieOptions(context, SystemStore.SessionLifetime));
        context.Features.Set(new IssuedSessionCookie());
    }

    public static bool IssuedSession(HttpContext context) => context.Features.Get<IssuedSessionCookie>() is not null;

    public static bool SignsInOnGet(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        && request.Path.StartsWithSegments("/auth/social", StringComparison.OrdinalIgnoreCase, out var rest)
        && rest.Value is { } tail
        && tail.TrimEnd('/').EndsWith("/callback", StringComparison.OrdinalIgnoreCase);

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
        Results.Json(
            new OAuthErrorResponse(errorCode, statusCode >= StatusCodes.Status500InternalServerError
                ? ApiErrorResult.InternalErrorMessage
                : description),
            ServerJson.Options,
            statusCode: statusCode);

    public static string? SessionCookie(HttpContext context) =>
        context.Request.Cookies.TryGetValue(RequestAuth.SessionCookieName, out var cookie) && cookie is { Length: > 0 } ? cookie : null;

    public static async ValueTask RevokePriorSessionAsync(HttpContext context, SystemStore systemStore, string issuedToken, CancellationToken cancellationToken)
    {
        if (SessionCookie(context) is { } prior && !string.Equals(prior, issuedToken, StringComparison.Ordinal))
        {
            await systemStore.RevokeSessionAsync(prior, cancellationToken);
        }
    }

    public static async ValueTask<IResult> SignedInAsync(HttpContext context, SystemStore systemStore, AuthResponse auth, CancellationToken cancellationToken)
    {
        await RevokePriorSessionAsync(context, systemStore, auth.Token, cancellationToken);
        AppendSessionCookie(context, auth.Token);
        return Results.Json(auth, ServerJson.Options, statusCode: StatusCodes.Status200OK);
    }

    public static IResult Busy(HttpContext context, TimeSpan retryAfter)
    {
        SetRetryAfter(context, retryAfter);
        return RequestAuth.ErrorResult(
            StatusCodes.Status503ServiceUnavailable,
            "auth_busy",
            "Authentication is temporarily unavailable. Retry shortly.");
    }

    public static IResult Throttled(HttpContext context, TimeSpan retryAfter)
    {
        var seconds = SetRetryAfter(context, retryAfter);
        return RequestAuth.ErrorResult(
            StatusCodes.Status429TooManyRequests,
            "rate_limited",
            $"Too many sign-in attempts for this account. Retry after {seconds} seconds.");
    }

    public static IResult AccountLocked(HttpContext context, TimeSpan retryAfter)
    {
        var seconds = SetRetryAfter(context, retryAfter);
        return RequestAuth.ErrorResult(
            StatusCodes.Status429TooManyRequests,
            "account_locked",
            $"Too many failed sign-in attempts for this account. Retry after {seconds} seconds.");
    }

    public static IResult MfaLocked(HttpContext context, TimeSpan retryAfter)
    {
        var seconds = SetRetryAfter(context, retryAfter);
        return RequestAuth.ErrorResult(
            StatusCodes.Status429TooManyRequests,
            "mfa_locked",
            $"Too many invalid two-factor codes. Retry after {seconds} seconds.");
    }

    public static IResult TooManyEmails(HttpContext context, TimeSpan retryAfter)
    {
        var seconds = SetRetryAfter(context, retryAfter);
        return RequestAuth.ErrorResult(
            StatusCodes.Status429TooManyRequests,
            "rate_limited",
            $"Too many emails were requested for this account. Retry after {seconds} seconds.");
    }

    public static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
    }

    private static long SetRetryAfter(HttpContext context, TimeSpan retryAfter)
    {
        var seconds = Math.Max(1L, (long)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return seconds;
    }

    private static bool UseSecureCookies(HttpContext context) =>
        context.Request.IsHttps
        || context.RequestServices.GetRequiredService<ServerConfig>().PublicUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static CookieOptions SessionCookieOptions(HttpContext context, TimeSpan? maxAge) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = UseSecureCookies(context),
            Path = "/",
            MaxAge = maxAge,
        };

    private static CookieOptions SocialStateCookieOptions(HttpContext context, TimeSpan? maxAge) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = UseSecureCookies(context),
            Path = SocialStateCookiePath,
            MaxAge = maxAge,
        };
}
