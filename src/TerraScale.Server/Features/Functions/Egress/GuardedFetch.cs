using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace TerraScale.Server.Features.Functions.Egress;

public sealed record EgressPolicy(
    int MaxRedirects,
    long MaxRequestBytes,
    long MaxResponseBytes,
    TimeSpan DefaultTimeout,
    IReadOnlySet<int> AllowedPorts,
    IReadOnlyDictionary<string, IPAddress> TestHosts,
    IReadOnlySet<IPEndPoint> TestEndpoints)
{
    public static IReadOnlySet<int> StandardPorts { get; } = new HashSet<int> { 80, 443, 8080, 8443 };

    public static EgressPolicy Production { get; } =
        new(5, 6 * 1024 * 1024, 10 * 1024 * 1024, TimeSpan.FromSeconds(30), StandardPorts, new Dictionary<string, IPAddress>(), new HashSet<IPEndPoint>());
}

public sealed record HostFetchRequest(
    string Method,
    string Url,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    ReadOnlyMemory<byte> Body,
    TimeSpan? Timeout,
    bool AllowPlainHttp,
    IReadOnlyList<KeyValuePair<string, string>> AddedHeaders,
    string Redirect = "follow");

public sealed record HostFetchResponse(int Status, string StatusText, IReadOnlyList<KeyValuePair<string, string>> Headers, ReadOnlyMemory<byte> Body, string Url, bool Redirected);

public sealed record HostFetchBlocked(string Code, string Message);

public sealed record HostFetchTimedOut(TimeSpan After);

public sealed record HostFetchFailed(string Message);

public readonly union HostFetchOutcome(HostFetchResponse, HostFetchBlocked, HostFetchTimedOut, HostFetchFailed);

public sealed class GuardedFetch : IDisposable
{
    public const string UserAgent = "TerraScale-Functions";

    private static readonly HashSet<string> ForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "connection", "keep-alive", "proxy-authorization", "proxy-connection", "te", "trailer",
        "transfer-encoding", "upgrade", "content-length", "expect", "user-agent", "x-terrascale-function",
    };

    private static readonly HashSet<string> CrossOriginStripped = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "cookie", "x-api-key",
    };

    private readonly EgressPolicy policy;
    private readonly Func<IReadOnlyList<(IPAddress Network, int Prefix)>> deniedNetworks;
    private readonly HttpClient client;

    public GuardedFetch(EgressPolicy policy, Func<IReadOnlyList<(IPAddress Network, int Prefix)>> deniedNetworks)
    {
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        this.deniedNetworks = deniedNetworks ?? throw new ArgumentNullException(nameof(deniedNetworks));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            MaxConnectionsPerServer = 64,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxResponseHeadersLength = 64,
            ConnectCallback = ConnectAsync,
        };
        client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public EgressPolicy Policy => policy;

    public async ValueTask<HostFetchOutcome> SendAsync(HostFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Body.Length > policy.MaxRequestBytes)
        {
            return new HostFetchBlocked("request_too_large", $"the request body is larger than {policy.MaxRequestBytes} bytes");
        }

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var url))
        {
            return new HostFetchBlocked("invalid_url", "the URL is not an absolute URL");
        }

        if (!HttpMethodIsValid(request.Method))
        {
            return new HostFetchBlocked("invalid_method", "the method is not a valid HTTP method");
        }

        var timeout = request.Timeout is { } asked && asked > TimeSpan.Zero && asked < policy.DefaultTimeout ? asked : policy.DefaultTimeout;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var method = new HttpMethod(request.Method.ToUpperInvariant());
        var headers = request.Headers;
        var body = request.Body;
        var redirected = false;
        try
        {
            for (var hop = 0; ; hop++)
            {
                if (CheckUrl(url, request.AllowPlainHttp) is { } refused)
                {
                    return refused;
                }

                using var message = Build(method, url, headers, body, request.AddedHeaders);
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location && request.Redirect != "manual")
                {
                    if (request.Redirect == "error")
                    {
                        return new HostFetchFailed("the response was a redirect and the request asked for redirect error");
                    }

                    if (hop >= policy.MaxRedirects)
                    {
                        return new HostFetchBlocked("too_many_redirects", $"the request was redirected more than {policy.MaxRedirects} times");
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                    if (!SameOrigin(url, next))
                    {
                        headers = [.. headers.Where(header => !CrossOriginStripped.Contains(header.Key))];
                    }

                    if (response.StatusCode == HttpStatusCode.SeeOther
                        || (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found && method == HttpMethod.Post))
                    {
                        method = HttpMethod.Get;
                        body = ReadOnlyMemory<byte>.Empty;
                    }

                    url = next;
                    redirected = true;
                    continue;
                }

                return await ReadAsync(response, url, redirected, limit.Token).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException error) when (Blocked(error) is { } reason)
        {
            return new HostFetchBlocked(reason, Explain(reason));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HostFetchTimedOut(timeout);
        }
        catch (HttpRequestException error)
        {
            return new HostFetchFailed(error.HttpRequestError.ToString());
        }
        catch (IOException error) when (Blocked(error) is { } reason)
        {
            return new HostFetchBlocked(reason, Explain(reason));
        }
        catch (IOException)
        {
            return new HostFetchFailed("the connection failed");
        }
    }

    public void Dispose() => client.Dispose();

    private static string Explain(string reason) => reason switch
    {
        "address_not_allowed" => "the host resolves to an address functions may not reach (private, loopback, link-local, metadata or a TerraScale node)",
        "no_address" => "the host has no address",
        _ => reason.Replace('_', ' '),
    };

    private static bool HttpMethodIsValid(string method) =>
        method is { Length: > 0 and <= 16 } && method.All(static c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z');

    private HostFetchBlocked? CheckUrl(Uri url, bool allowPlainHttp)
    {
        if (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && (allowPlainHttp || TestEndpoint(url))))
        {
            return new HostFetchBlocked("scheme_not_allowed", "only https URLs are allowed; plain http needs the environment setting allowInsecureHttp");
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            return new HostFetchBlocked("credentials_in_url", "credentials in the URL are not allowed; send them in a header");
        }

        if (!policy.AllowedPorts.Contains(url.Port) && !TestEndpoint(url))
        {
            return new HostFetchBlocked("port_not_allowed", "only ports 80, 443, 8080 and 8443 are allowed");
        }

        var host = url.IdnHost.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return new HostFetchBlocked("address_not_allowed", Explain("address_not_allowed"));
        }

        return null;
    }

    private bool TestEndpoint(Uri url) =>
        policy.TestEndpoints.Count > 0
        && IPAddress.TryParse(url.IdnHost.Trim('[', ']'), out var address)
        && policy.TestEndpoints.Contains(new IPEndPoint(address, url.Port));

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var literal = IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var parsed) ? parsed : null;
        IPAddress[] addresses;
        if (literal is not null)
        {
            addresses = [literal];
        }
        else if (policy.TestHosts.TryGetValue(endpoint.Host.TrimEnd('.').ToLowerInvariant(), out var mapped))
        {
            addresses = [mapped];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        }

        if (addresses.Length == 0)
        {
            throw new EgressBlockedException("no_address");
        }

        var denied = deniedNetworks();
        foreach (var address in addresses)
        {
            var exact = literal is not null && policy.TestEndpoints.Contains(new IPEndPoint(address, endpoint.Port));
            if (!exact && !EgressAddresses.IsPublic(address, denied))
            {
                throw new EgressBlockedException("address_not_allowed");
            }
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static HttpRequestMessage Build(
        HttpMethod method,
        Uri url,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        ReadOnlyMemory<byte> body,
        IReadOnlyList<KeyValuePair<string, string>> added)
    {
        var message = new HttpRequestMessage(method, url) { Version = HttpVersion.Version11 };
        if (!body.IsEmpty)
        {
            message.Content = new ReadOnlyMemoryContent(body);
        }

        foreach (var (name, value) in headers)
        {
            if (ForbiddenHeaders.Contains(name) || name.Any(char.IsControl) || value.Any(static c => c is '\r' or '\n' or '\0'))
            {
                continue;
            }

            if (!message.Headers.TryAddWithoutValidation(name, value) && message.Content is { } content)
            {
                _ = content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        _ = message.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        foreach (var (name, value) in added)
        {
            _ = message.Headers.TryAddWithoutValidation(name, value);
        }

        return message;
    }

    private async ValueTask<HostFetchOutcome> ReadAsync(HttpResponseMessage response, Uri url, bool redirected, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > policy.MaxResponseBytes)
        {
            return new HostFetchBlocked("response_too_large", $"the response is larger than {policy.MaxResponseBytes} bytes");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > policy.MaxResponseBytes)
            {
                return new HostFetchBlocked("response_too_large", $"the response is larger than {policy.MaxResponseBytes} bytes");
            }

            buffer.Write(chunk, 0, read);
        }

        var headers = new List<KeyValuePair<string, string>>();
        Collect(headers, response.Headers);
        Collect(headers, response.Content.Headers);
        return new HostFetchResponse((int)response.StatusCode, response.ReasonPhrase ?? string.Empty, headers, buffer.ToArray(), url.AbsoluteUri, redirected);
    }

    private static void Collect(List<KeyValuePair<string, string>> target, HttpHeaders source)
    {
        foreach (var (name, values) in source)
        {
            if (!name.Equals("set-cookie", StringComparison.OrdinalIgnoreCase))
            {
                target.Add(new(name.ToLowerInvariant(), string.Join(", ", values)));
            }
        }
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.Moved or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool SameOrigin(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;

    private static string? Blocked(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is EgressBlockedException blocked)
            {
                return blocked.Reason;
            }
        }

        return null;
    }

    private sealed class EgressBlockedException(string reason) : IOException(reason)
    {
        public string Reason { get; } = reason;
    }
}
