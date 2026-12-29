using System.Net;

namespace TerraScale;

internal static class SdkRedirects
{
    private static readonly string[] ReadOnlyPosts =
    [
        "/query",
        "/search",
        "/vector-search",
        "/aggregate",
        "/live",
        "/database-directory/resolve",
        "/projects/invites/preview",
    ];

    public static bool IsWrite(HttpMethod method, string path)
    {
        if (method == HttpMethod.Get || method == HttpMethod.Head)
        {
            return false;
        }
        if (method != HttpMethod.Post)
        {
            return true;
        }
        var route = RouteSpan(path);
        foreach (var suffix in ReadOnlyPosts)
        {
            var suf = suffix.AsSpan();
            if (route.EndsWith(suf, StringComparison.Ordinal) || (route.Length == suf.Length - 1 && route.SequenceEqual(suf[1..])))
            {
                return false;
            }
        }
        return true;
    }

    private static ReadOnlySpan<char> RouteSpan(string path)
    {
        var span = path.AsSpan();
        var query = span.IndexOf('?');
        return (query >= 0 ? span[..query] : span).TrimStart('/');
    }

    public static bool IsRedirect(HttpStatusCode status) => (int)status is 301 or 302 or 303 or 307 or 308;

    public static ApiFailure? FailureOf(HttpRequestMessage request, HttpMethod method, Uri sent, bool authorized, string path, HttpResponseMessage response)
    {
        var moved = request.RequestUri is { } current && current != sent;
        if (request.Method != method || (moved && authorized && request.Headers.Authorization is null))
        {
            return new TransportFailure(Describe(request.RequestUri, path), OutcomeUnknown: true) { Code = ApiErrorCodes.Redirected };
        }
        if (!IsRedirect(response.StatusCode))
        {
            return null;
        }
        var target = response.Headers.Location is { } location && Uri.TryCreate(sent, location, out var landing) ? landing : null;
        return new UnexpectedResponse((int)response.StatusCode, ApiErrorCodes.Redirected, Describe(target, path));
    }

    private static string Describe(Uri? target, string path)
    {
        if (target is not { Host.Length: > 0 })
        {
            return "This address redirects to another address. Use the final address as the base URL.";
        }
        var route = $"/{RouteOf(path)}";
        var prefix = target.AbsolutePath.EndsWith(route, StringComparison.Ordinal) ? target.AbsolutePath[..^route.Length] : "";
        return $"This address redirects to {target.Scheme}://{target.Authority}{prefix}. Use that as the base URL.";
    }

    private static string RouteOf(string path)
    {
        var query = path.IndexOf('?', StringComparison.Ordinal);
        return (query >= 0 ? path[..query] : path).TrimStart('/');
    }
}

internal sealed class ReadRedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public static readonly HttpRequestOptionsKey<bool> KeepAddress = new("TerraScale.KeepAddress");

    private const int MaxRedirects = 50;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (request.Options.TryGetValue(KeepAddress, out var keep) && keep)
        {
            return response;
        }
        for (var redirects = 0; redirects < MaxRedirects && TargetOf(request, response) is { } target; redirects++)
        {
            var status = (int)response.StatusCode;
            if (status is 303 ? request.Method != HttpMethod.Head : status is 301 or 302 && request.Method == HttpMethod.Post)
            {
                request.Method = HttpMethod.Get;
                request.Content = null;
            }
            request.Headers.Authorization = null;
            request.RequestUri = target;
            response.Dispose();
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        return response;
    }

    private static Uri? TargetOf(HttpRequestMessage request, HttpResponseMessage response)
    {
        if (!SdkRedirects.IsRedirect(response.StatusCode) || request.RequestUri is not { } current || response.Headers.Location is not { } location || !Uri.TryCreate(current, location, out var target))
        {
            return null;
        }
        var downgraded = current.Scheme == Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttps;
        return downgraded || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) ? null : target;
    }
}
