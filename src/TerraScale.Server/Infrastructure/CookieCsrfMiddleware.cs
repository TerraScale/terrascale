using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Infrastructure;

public readonly record struct CsrfTrusted(string Source);

public readonly record struct CsrfBlocked(string Reason);

public readonly union CsrfDecision(CsrfTrusted, CsrfBlocked);

public sealed class CookieCsrfMiddleware(RequestDelegate next, ServerConfig config, PeerAuth? peerAuth = null)
{
    public const string DatastarRequestHeader = "Datastar-Request";

    private readonly Uri? _publicOrigin = Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var parsed) ? parsed : null;

    private readonly bool _enforcePublicOrigin = !ServerConfig.IsLoopbackUrl(config.PublicUrl);

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var method = request.Method;
        if (HttpMethods.IsGet(method)
            || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method)
            || !IsUnsafeMethod(method)
            || HasBearer(request)
            || (!HasSessionCookie(request) && !IsBrowserAuthForm(request))
            || IsTrustedRegionHop(context))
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

    private bool IsTrustedRegionHop(HttpContext context) =>
        !HttpHardeningMiddleware.IsPublicForwarded(context.Request)
        && peerAuth is not null
        && context.Request.Headers.TryGetValue(DatabaseRegions.RegionHopHeader, out var values)
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values.ToString())
        && peerAuth.Verify(context) is PeerAuthorized;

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
            return fetchSite is "same-origin"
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

        return new CsrfBlocked("Cookie-authenticated requests must carry an Origin, Sec-Fetch-Site or Referer header; use a Bearer token for non-browser clients.");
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
        var sameAsRequest = request.Host.HasValue
            && Uri.TryCreate($"{scheme}://{request.Host.Value}", UriKind.Absolute, out var requestOrigin)
            && SameOrigin(uri, requestOrigin);
        if (!sameAsRequest)
        {
            return false;
        }

        return !_enforcePublicOrigin || _publicOrigin is not { } configured || IsPublicSubdomain(uri, configured);
    }

    private static bool IsPublicSubdomain(Uri candidate, Uri publicOrigin) =>
        string.Equals(candidate.Scheme, publicOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
        && candidate.Port == publicOrigin.Port
        && candidate.Host.EndsWith("." + publicOrigin.Host, StringComparison.OrdinalIgnoreCase)
        && candidate.Host.IndexOf('.', StringComparison.Ordinal) == candidate.Host.Length - publicOrigin.Host.Length - 1;

    private static bool SameOrigin(Uri left, Uri right) =>
        Uri.Compare(left, right, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static bool IsUnsafeMethod(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    private static bool HasBearer(HttpRequest request)
    {
        var auth = request.Headers.Authorization;
        if (auth.Count == 0)
        {
            return false;
        }

        var header = auth.Count == 1 ? auth[0] : auth.ToString();
        return header is not null
            && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && header.AsSpan("Bearer ".Length).Trim().Length > 0;
    }

    public static bool IsBrowserAuthForm(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!HttpMethods.IsPost(request.Method))
        {
            return false;
        }

        var path = request.Path.Value.AsSpan().TrimEnd('/');
        if (path.Length < 2 || path[1] is not ('l' or 'L' or 'r' or 'R' or 'f' or 'F' or 'v' or 'V'))
        {
            return false;
        }

        return path.Equals(DashboardUrls.Login, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.LoginMfa, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.LoginCode, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.LoginMagic, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.Register, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.Logout, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.ForgotPassword, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.ResetPassword, StringComparison.OrdinalIgnoreCase)
            || path.Equals(DashboardUrls.VerifyEmail, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasSessionCookie(HttpRequest request) =>
        request.Headers.Cookie.Count > 0
        && request.Cookies.TryGetValue(RequestAuth.SessionCookieName, out var cookie)
        && cookie is { Length: > 0 };

    private static async Task RejectAsync(HttpContext context, CsrfBlocked blocked)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (string.Equals(context.Request.Headers[DatastarRequestHeader].ToString(), "true", StringComparison.OrdinalIgnoreCase))
        {
            await DashboardResponses
                .Toast(DashboardTones.Danger, "This action was blocked because it did not come from this TerraScale console. Reload the page and try again.", "Request blocked")
                .ExecuteAsync(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        RequestErrorContext.SetCode(context, "csrf_blocked");
        await context.Response.WriteAsJsonAsync(
            new ApiError("csrf_blocked", blocked.Reason, context.TraceIdentifier),
            ServerJson.Options,
            context.RequestAborted);
    }
}
