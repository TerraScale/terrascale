using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Engine.Replication;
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
    ReplicationCoordinator coordinator,
    TimeProvider time) : IDisposable
{
    internal const string Prefix = "/internal/hosting";
    private const string OriginHeader = "X-TerraScale-App-Origin";
    private const string PathHeader = "X-TerraScale-App-Path";
    private static readonly object Proxied = new();
    private static readonly string[] RequestHeaders =
    [
        "Accept", "Content-Type", "Cookie", "Datastar-Request", "If-Modified-Since", "If-None-Match", "If-Range",
        "Origin", "Range", "Referer", "Sec-Fetch-Mode", "Sec-Fetch-Site", "Stripe-Signature", "X-App-View",
    ];
    private static readonly string[] ResponseHeaders =
    [
        "Accept-Ranges", "Cache-Control", "Content-Disposition", "Content-Length", "Content-Range",
        "Content-Security-Policy", "Content-Type", "Cross-Origin-Resource-Policy", "ETag", "Last-Modified",
        "Location", "Referrer-Policy", "Retry-After", "Set-Cookie", "X-App-Version", "X-Content-Type-Options",
        "X-Frame-Options", AppRegions.RegionHeader, AppRegions.PrimaryHeader, AppRegions.RegionsHeader,
    ];

    private sealed class PublishedBookmarkSlot
    {
        public CausalBookmark? Bookmark { get; set; }
    }

    private readonly AsyncLocal<PublishedBookmarkSlot?> publishedBookmark = new();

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
            await ReceiveMutationAsync(context, peer);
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
            await AppEndpointSupport.Error(new HostingError(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Reduce the size of your upload or form.")).ExecuteAsync(context);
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
        var started = time.GetTimestamp();
        using var timer = new CancellationTokenSource(replication.RpcTimeout, time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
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
        catch (Exception error) when (!ct.IsCancellationRequested && IsPayloadTooLarge(error))
        {
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            ResetErrorResponse(context);
            await AppEndpointSupport.Error(new HostingError(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Reduce the size of your upload or form.")).ExecuteAsync(context);
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && error is HttpRequestException or IOException or OperationCanceledException)
        {
            discovery.RecordFailure(peer.Node, error.Message, started);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            ResetErrorResponse(context);
            await AppEndpointSupport.Error(AppRegions.Unavailable(placement)).ExecuteAsync(context);
        }
    }

    private async Task CopyBodyAsync(HttpResponseMessage upstream, HttpContext context, CancellationToken ct)
    {
        var idle = TimeSpan.FromMinutes(1);
        var live = upstream.Content.Headers.ContentType?.MediaType == "text/event-stream";
        if (live)
        {
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await context.Response.Body.FlushAsync(ct);
        }
        using var openTimer = new CancellationTokenSource(idle, time);
        using var openLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, openTimer.Token);
        await using var stream = await upstream.Content.ReadAsStreamAsync(openLinked.Token);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                using var readTimer = new CancellationTokenSource(idle, time);
                using var readLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, readTimer.Token);
                var read = await stream.ReadAsync(buffer, readLinked.Token);
                if (read <= 0)
                {
                    break;
                }
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                if (live)
                {
                    await context.Response.Body.FlushAsync(ct);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal async ValueTask<bool> PullReleaseAsync(AppKey key, string version, string? writerNode, CancellationToken ct)
    {
        var pulled = false;
        if (writerNode is { Length: > 0 } && writerNode != server.Node && await TryPullSystemAsync(writerNode, ct))
        {
            pulled = true;
            var ready = await bundles.GetAsync(key, version, ct) switch
            {
                byte[] => true,
                HostingError => false,
            };
            if (ready)
            {
                return true;
            }
        }
        if (CatalogNode() is { Length: > 0 } owner && owner != server.Node && owner != writerNode
            && await TryPullSystemAsync(owner, ct))
        {
            pulled = true;
        }
        return pulled;
    }

    private async ValueTask<bool> TryPullSystemAsync(string node, CancellationToken ct)
    {
        if (discovery.Find(node) is null || !discovery.IsReachable(node))
        {
            return false;
        }
        var started = time.GetTimestamp();
        try
        {
            return await coordinator.PullSystemFromPeerAsync(node, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && error is HttpRequestException or IOException or OperationCanceledException)
        {
            discovery.RecordFailure(node, error.Message, started);
            return false;
        }
    }

    private static bool IsPayloadTooLarge(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
            {
                return true;
            }
        }
        return false;
    }

    private static void ResetErrorResponse(HttpContext context)
    {
        context.Response.Clear();
        context.Response.Headers[RequestIdentity.Header] = context.TraceIdentifier;
        AppWeb.ApplySecurityHeaders(context.Response);
    }

    private static bool TryReadBookmark(HttpResponseHeaders headers, out CausalBookmark bookmark)
    {
        if (headers.TryGetValues(ReplicationBookmarkMiddleware.BookmarkHeader, out var values))
        {
            foreach (var raw in values)
            {
                if (CausalBookmark.TryParse(raw, out bookmark))
                {
                    return true;
                }
            }
        }
        bookmark = default;
        return false;
    }

    private static bool TryReadBookmark(HttpRequest request, out CausalBookmark bookmark)
    {
        if (request.Headers.TryGetValue(ReplicationBookmarkMiddleware.BookmarkHeader, out var values) && values.Count > 0)
        {
            var raw = values.Count == 1 ? values[0] : values.ToString();
            if (CausalBookmark.TryParse(raw, out bookmark))
            {
                return true;
            }
        }
        bookmark = default;
        return false;
    }

    public void Dispose()
    {
        http.Dispose();
        publicationGates.Dispose();
    }
}
