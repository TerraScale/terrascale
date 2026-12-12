using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Dashboard.Pages.Auth.Models;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

internal static class AuthRequest
{
    private const string MfaDestinationCookie = "ts_mfa_next";

    public static string NextFrom(HttpContext context, DashboardForm? form = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (form is null && context.Request.Path.Equals(DashboardUrls.LoginMagic, StringComparison.OrdinalIgnoreCase)
            && context.Request.Query.ContainsKey("token"))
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
        if (destination != DashboardUrls.AppHome)
        {
            var encoded = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(destination));
            context.Response.Cookies.Append(MfaDestinationCookie, $"{ChallengeId(challengeToken)}.{encoded}", DashboardCookies.MfaOptions(context));
        }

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

    private static string SafeDestination(string raw) =>
        raw.Any(static c => c > '~') ? DashboardUrls.AppHome : DashboardUrls.SafeNext(raw);
}
