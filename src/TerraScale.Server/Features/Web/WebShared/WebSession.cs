using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.WebShared;

public readonly union WebSessionOutcome(AuthenticatedUser, UnauthorizedCaller);

public static class WebSession
{
    public static async ValueTask<WebSessionOutcome> ResolveUserAsync(
        RequestAuth auth,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => user,
            AuthenticatedApiKey => new UnauthorizedCaller("Dashboard requires a user session."),
            UnauthorizedCaller unauthorized => unauthorized,
            null => new UnauthorizedCaller("Missing session."),
        };
    }

    public static string SafeNextUrl(string? raw, string fallback = "/app") =>
        raw is { Length: > 0 }
            && raw[0] == '/'
            && (raw.Length == 1 || raw[1] != '/')
            && !raw.Contains('\\', StringComparison.Ordinal)
            && !raw.Contains('\r', StringComparison.Ordinal)
            && !raw.Contains('\n', StringComparison.Ordinal)
            ? raw
            : fallback;

    public static string RouteValue(HttpContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.RouteValues.TryGetValue(key, out var val) && val?.ToString() is { } text ? text : string.Empty;
    }

    public static string QueryValue(HttpContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Query.TryGetValue(key, out var vals) && vals.Count > 0 && vals[0] is { } text ? text : string.Empty;
    }
}
