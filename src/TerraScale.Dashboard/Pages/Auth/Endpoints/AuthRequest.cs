using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Dashboard.Pages.Auth.Models;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

internal static class AuthRequest
{
    public const string EndsKeysField = "keys";

    private const string MfaDestinationCookie = "ts_mfa_next";

    public static bool EndsKeys(string value) => value == "1";

    public static string NextFrom(HttpContext context, DashboardForm? form = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (form is null && context.Request.Path.Equals(DashboardUrls.LoginMagic, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(DashboardUrls.Query(context, "token")))
        {
            return DashboardUrls.AppHome;
        }

        var fromForm = form?["next"];
        return SafeDestination(fromForm is { Length: > 0 } ? fromForm : DashboardUrls.Query(context, "next"));
    }

    public static string BeginMfa(HttpContext context, string challengeToken, string next)
    {
        var destination = SafeDestination(next);
        DashboardCookies.SetMfaChallenge(context, challengeToken);
        var encoded = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(destination));
        context.Response.Cookies.Append(MfaDestinationCookie, $"{ChallengeId(challengeToken)}.{encoded}", DashboardCookies.MfaOptions(context));

        return DashboardUrls.LoginMfa;
    }

    public static AuthMfaRequired? ReadMfa(HttpContext context, string fallback)
    {
        if (DashboardCookies.Read(context, DashboardCookies.MfaChallenge) is not { } challengeToken)
        {
            return null;
        }

        var cookie = DashboardCookies.Read(context, MfaDestinationCookie);
        var prefix = $"{ChallengeId(challengeToken)}.";
        if (cookie is null || !cookie.StartsWith(prefix, StringComparison.Ordinal))
        {
            return new AuthMfaRequired(challengeToken, fallback);
        }

        Span<byte> destination = stackalloc byte[2048];
        var next = Base64Url.TryDecodeFromChars(cookie.AsSpan(prefix.Length), destination, out var written)
            ? SafeDestination(Encoding.UTF8.GetString(destination[..written]))
            : DashboardUrls.AppHome;
        return new AuthMfaRequired(challengeToken, next);
    }

    public static void ClearMfa(HttpContext context)
    {
        DashboardCookies.ClearMfaChallenge(context);
        if (context.Request.Cookies.ContainsKey(MfaDestinationCookie))
        {
            context.Response.Cookies.Delete(MfaDestinationCookie, DashboardCookies.MfaOptions(context));
        }
    }

    private static string ChallengeId(string token) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string SafeDestination(string raw)
    {
        if (raw.Any(static c => c > '~'))
        {
            return DashboardUrls.AppHome;
        }

        var destination = DashboardUrls.SafeNext(raw);
        return IsAuthPath(destination) ? DashboardUrls.AppHome : destination;
    }

    private static bool IsAuthPath(string destination)
    {
        var end = destination.AsSpan().IndexOfAny('?', '#');
        var path = end >= 0 ? destination[..end] : destination;
        string[] authPaths =
        [
            DashboardUrls.Login,
            DashboardUrls.Register,
            DashboardUrls.Logout,
            DashboardUrls.ForgotPassword,
            DashboardUrls.ResetPassword,
            DashboardUrls.VerifyEmail,
            "/auth",
        ];
        foreach (var authPath in authPaths)
        {
            if (path.Equals(authPath, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith($"{authPath}/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
