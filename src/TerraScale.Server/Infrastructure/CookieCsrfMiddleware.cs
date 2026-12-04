using TerraScale.Dashboard.Runtime;

namespace TerraScale.Server.Infrastructure;

public readonly record struct CsrfTrusted(string Source);

public readonly record struct CsrfBlocked(string Reason);

public readonly union CsrfDecision(CsrfTrusted, CsrfBlocked);

public sealed class CookieCsrfMiddleware(ServerConfig config)
{
    private readonly Uri? _publicOrigin = Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var parsed) ? parsed : null;

    public Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var request = context.Request;
        if (!IsUnsafeMethod(request.Method) || HasBearer(request) || (!HasSessionCookie(request) && !IsBrowserAuthForm(request)))
        {
            return next(context);
        }

        var decision = Evaluate(request);
        return decision switch
        {
            CsrfTrusted => next(context),
            CsrfBlocked blocked => RejectAsync(context, blocked),
        };
    }

    public CsrfDecision Evaluate(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0)
        {
            return IsAllowedOrigin(origin, request)
                ? new CsrfTrusted("origin")
                : new CsrfBlocked($"Origin '{origin}' is not allowed to use cookie authentication.");
        }

        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0)
        {
            return fetchSite is "same-origin" or "none"
                ? new CsrfTrusted("sec-fetch-site")
                : new CsrfBlocked($"Sec-Fetch-Site '{fetchSite}' is not allowed to use cookie authentication.");
        }

        var referer = request.Headers.Referer.ToString();
        if (referer.Length > 0)
        {
            return IsAllowedOrigin(referer, request)
                ? new CsrfTrusted("referer")
                : new CsrfBlocked("Referer origin is not allowed to use cookie authentication.");
        }

        return new CsrfTrusted("non-browser");
    }

    private bool IsAllowedOrigin(string candidate, HttpRequest request)
    {
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        if (_publicOrigin is { } publicOrigin && SameOrigin(uri, publicOrigin))
        {
            return true;
        }

        var requiresHttps = _publicOrigin is { Scheme: "https" };
        if (requiresHttps && uri.Scheme != "https")
        {
            return false;
        }

        var scheme = requiresHttps ? "https" : request.Scheme;
        return request.Host.HasValue
            && Uri.TryCreate($"{scheme}://{request.Host.Value}", UriKind.Absolute, out var requestOrigin)
            && SameOrigin(uri, requestOrigin);
    }

    private static bool SameOrigin(Uri left, Uri right) =>
        Uri.Compare(left, right, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static bool IsUnsafeMethod(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    private static bool HasBearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header["Bearer ".Length..].Trim().Length > 0;
    }

    public static bool IsBrowserAuthForm(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return HttpMethods.IsPost(request.Method)
            && (request.Path.Equals(DashboardUrls.Login, StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals(DashboardUrls.Register, StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals(DashboardUrls.Logout, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasSessionCookie(HttpRequest request) =>
        request.Cookies.TryGetValue(RequestAuth.SessionCookieName, out var cookie) && cookie is { Length: > 0 };

    private static async Task RejectAsync(HttpContext context, CsrfBlocked blocked)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(
            new ApiError("csrf_blocked", blocked.Reason, context.TraceIdentifier),
            ServerJson.Options,
            context.RequestAborted);
    }
}
