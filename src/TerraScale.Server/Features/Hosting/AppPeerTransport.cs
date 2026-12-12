using System.Buffers;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppPeerTransport(
    ServerConfig server,
    ReplicationConfig replication,
    PeerDiscovery discovery,
    PeerAuth authentication,
    AppRegions regions,
    AppOrigins origins,
    AppCatalog catalog,
    AppBundles bundles,
    ReplicationCoordinator coordinator) : IDisposable
{
    internal const string Prefix = "/internal/hosting";
    private const string OriginHeader = "X-TerraScale-App-Origin";
    private const string PathHeader = "X-TerraScale-App-Path";
    private static readonly object Proxied = new();
    private static readonly string[] RequestHeaders =
    [
        "Accept", "Content-Type", "Cookie", "Datastar-Request", "Origin", "Range", "Referer", "Sec-Fetch-Mode",
        "Sec-Fetch-Site", "Stripe-Signature", "X-App-View",
    ];
    private static readonly string[] ResponseHeaders =
    [
        "Accept-Ranges", "Cache-Control", "Content-Disposition", "Content-Length", "Content-Range",
        "Content-Security-Policy", "Content-Type", "Cross-Origin-Resource-Policy", "ETag", "Last-Modified",
        "Location", "Referrer-Policy", "Retry-After", "Set-Cookie", "X-App-Version", "X-Content-Type-Options",
        "X-Frame-Options", AppRegions.RegionHeader, AppRegions.PrimaryHeader, AppRegions.RegionsHeader,
    ];

    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        EnableMultipleHttp2Connections = true,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private HttpRequestMessage CreateRequest(PeerDescriptor peer, HttpMethod method, string target)
    {
        var message = new HttpRequestMessage(method, peer.Url + Prefix + target)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        message.Headers.Add(PeerAuth.HeaderName, replication.PeerSecretValue);
        message.Headers.Add(PeerAuth.NodeHeaderName, server.Node);
        return message;
    }

    internal async Task ReceiveAsync(HttpContext context, PathString target)
    {
        var request = context.Request;
        if (server.InternalPort is { } port && context.Connection.LocalPort != port
            || !Authorized(context)
            || discovery.Find(request.Headers[PeerAuth.NodeHeaderName].ToString()) is not { } peer)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        request.Headers.Remove(PeerAuth.HeaderName);
        request.Headers.Remove(PeerAuth.NodeHeaderName);
        if (target == "/manage" && HttpMethods.IsPost(request.Method))
        {
            await ReceiveMutationAsync(context);
            return;
        }
        if (target == "/publish" && HttpMethods.IsPost(request.Method))
        {
            await ReceivePublicationAsync(context, peer);
            return;
        }

        var path = request.Headers[PathHeader].ToString();
        if (target != "/forward" || path is not ['/', ..]
            || !Uri.TryCreate(request.Headers[OriginHeader].ToString(), UriKind.Absolute, out var origin)
            || origin.Scheme != (server.IsLocalDev && origin.Host.EndsWith(".localhost", StringComparison.Ordinal)
                ? Uri.UriSchemeHttp : Uri.UriSchemeHttps)
            || origin.PathAndQuery != "/" || origin.UserInfo.Length != 0 || origin.Fragment.Length != 0
            || origins.Resolve(origin.Host) is not { } key)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Items[Proxied] = true;
        request.Headers.Remove(OriginHeader);
        request.Headers.Remove(PathHeader);
        request.Path = PathString.FromUriComponent(path);
        request.Host = HostString.FromUriComponent(origin);
        request.Scheme = origin.Scheme;
        await context.RequestServices.GetRequiredService<AppWeb>().HandleAsync(context, key);
    }

    private bool Authorized(HttpContext context) => authentication.Verify(context) switch
    {
        PeerAuthorized => true,
        PeerUnauthorized or PeerRefused => false,
    };

    internal async Task ForwardAsync(HttpContext context, AppRecord record)
    {
        var request = context.Request;
        var placement = record.Placement!;
        if (context.Items.ContainsKey(Proxied) || record.WriterNode is null
            || discovery.Find(record.WriterNode) is not { } peer
            || DatabaseRegions.NormalizeRegion(peer.Region) != placement.PrimaryRegion
            || !discovery.IsReachable(peer.Node))
        {
            await AppEndpointSupport.Error(AppRegions.Unavailable(placement)).ExecuteAsync(context);
            return;
        }
        if (request.Method is not ("GET" or "HEAD" or "POST"))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var limit = request.Path == "/_files" ? AppFiles.MaxBytes + 8192 : HostingLimits.MaxRequestBytes;
        if (request.ContentLength > limit)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        using var message = CreateRequest(peer, new HttpMethod(request.Method), "/forward" + request.QueryString.ToUriComponent());
        message.Headers.Add(OriginHeader, request.Scheme + "://" + request.Host.ToUriComponent());
        message.Headers.Add(PathHeader, request.Path.ToUriComponent());
        if (HttpMethods.IsPost(request.Method))
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                size.MaxRequestBodySize = limit;
            }
            message.Content = new StreamContent(request.Body);
            message.Content.Headers.ContentLength = request.ContentLength;
        }
        foreach (var name in RequestHeaders)
        {
            if (request.Headers.TryGetValue(name, out var values) && !message.Headers.TryAddWithoutValidation(name, values.AsEnumerable()))
            {
                message.Content?.Headers.TryAddWithoutValidation(name, values.AsEnumerable());
            }
        }

        var ct = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(replication.RpcTimeout);
        try
        {
            using var upstream = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!upstream.Headers.Contains(AppRegions.RegionHeader))
            {
                await AppEndpointSupport.Error(AppRegions.Unavailable(placement)).ExecuteAsync(context);
                return;
            }
            context.Response.StatusCode = (int)upstream.StatusCode;
            foreach (var name in ResponseHeaders)
            {
                if (upstream.Headers.TryGetValues(name, out var values) || upstream.Content.Headers.TryGetValues(name, out values))
                {
                    context.Response.Headers[name] = values.ToArray();
                }
            }

            if (!HttpMethods.IsHead(request.Method))
            {
                await CopyBodyAsync(upstream, context, ct);
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && error is HttpRequestException or IOException or OperationCanceledException)
        {
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            context.Response.Clear();
            await AppEndpointSupport.Error(AppRegions.Unavailable(placement)).ExecuteAsync(context);
        }
    }

    private static async Task CopyBodyAsync(HttpResponseMessage upstream, HttpContext context, CancellationToken ct)
    {
        if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            await upstream.Content.CopyToAsync(context.Response.Body, ct);
            return;
        }

        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await context.Response.Body.FlushAsync(ct);
        await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (await stream.ReadAsync(buffer, ct) is > 0 and var read)
            {
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                await context.Response.Body.FlushAsync(ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        http.Dispose();
        publicationGates.Dispose();
    }
}
