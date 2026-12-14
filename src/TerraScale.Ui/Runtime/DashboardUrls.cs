namespace TerraScale.Ui.Runtime;

public static class DashboardUrls
{
    public const string AppHome = "/app";
    public const string Login = "/login";
    public const string LoginMfa = "/login/mfa";
    public const string LoginCode = "/login/code";
    public const string LoginMagic = "/login/magic";
    public const string LoginPasskeyOptions = "/login/passkey/options";
    public const string LoginPasskeyVerify = "/login/passkey/verify";
    public const string Register = "/register";
    public const string Logout = "/logout";
    public const string ForgotPassword = "/forgot-password";
    public const string ResetPassword = "/reset-password";
    public const string VerifyEmail = "/verify-email";
    public const string Docs = "/docs";
    public const string PublicDocs = "https://terrascale.tech/docs";
    public const string FreeReads = Docs + "/free-reads";
    public const string ReadCalculator = "/#read-calculator";
    public const string ApiDocs = "/api/docs";
    public const string OpenApi = "/openapi/terrascale.json";
    public const string Terms = "/terms";
    public const string Privacy = "/privacy";
    public const string Security = "/security";
    public const string Status = "https://status.terrascale.tech";
    public const string RegionHealth = "/regions";
    public const string Support = "mailto:support@terrascale.tech";

    public static string SafeNext(string? raw, string fallback = AppHome) =>
        raw is { Length: > 0 and <= 2048 }
            && raw[0] == '/'
            && (raw.Length == 1 || (raw[1] != '/' && raw[1] != '\\'))
            && !raw.Contains('\\', StringComparison.Ordinal)
            && !raw.Any(char.IsControl)
            && !PathOf(raw).Contains("//", StringComparison.Ordinal)
            ? raw
            : fallback;

    private static ReadOnlySpan<char> PathOf(string raw) =>
        raw.AsSpan(0, raw.AsSpan().IndexOfAny('?', '#') is var end and >= 0 ? end : raw.Length);

    public static string Append(string url, string name, string? value)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (value is not { Length: > 0 })
        {
            return url;
        }

        var separator = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{url}{separator}{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";
    }

    public static string WithNext(string path, string next) =>
        string.Equals(next, AppHome, StringComparison.Ordinal) ? path : $"{path}?next={Uri.EscapeDataString(next)}";

    public const string ReasonQuery = "reason";
    public const string SessionEndedReason = "expired";

    public static string LoginFor(string next, bool sessionEnded = false) =>
        $"{Login}?next={Uri.EscapeDataString(SafeNext(next))}{(sessionEnded ? $"&{ReasonQuery}={SessionEndedReason}" : string.Empty)}";

    public static string SocialStart(string provider, string next) =>
        $"/auth/social/{Uri.EscapeDataString(provider)}/start?next={Uri.EscapeDataString(SafeNext(next))}";

    public static string CurrentPathAndQuery(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Path.Value + context.Request.QueryString.Value;
    }

    public static string Query(HttpContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Query.TryGetValue(key, out var values) && values.Count > 0 && values[0] is { } text ? text : string.Empty;
    }

    public static string Route(HttpContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.RouteValues.TryGetValue(key, out var value) && value?.ToString() is { } text ? text : string.Empty;
    }
}
