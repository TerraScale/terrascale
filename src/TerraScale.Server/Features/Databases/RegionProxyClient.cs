using System.Buffers;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct RegionProxied(int StatusCode);

public readonly record struct RegionProxyTransportFailed(string Reason);

public readonly union RegionProxyOutcome(RegionProxied, RegionProxyTransportFailed);

public sealed partial class RegionProxyClient : IDisposable
{
    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade",
    };

    private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        PeerAuth.HeaderName,
        PeerAuth.NodeHeaderName,
        DatabaseRegions.RegionHopHeader,
    };

    private static readonly HashSet<string> SkippedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Server",
        "Date",
        "CDN-Cache-Control",
        "Cloudflare-CDN-Cache-Control",
        "Cache-Tag",
        DatabaseRegions.RegionsHeader,
    };

    private readonly HttpClient _http;
    private readonly ReplicationConfig _config;

    public RegionProxyClient(ReplicationConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public static bool HasRequestBody(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContentLength is > 0
            || request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            return true;
        }

        if (request.Headers.ContainsKey("Transfer-Encoding"))
        {
            return true;
        }

        return HttpMethods.IsPost(request.Method)
            || HttpMethods.IsPut(request.Method)
            || HttpMethods.IsPatch(request.Method);
    }

    public async ValueTask<RegionProxyOutcome> ForwardAsync(
        HttpContext context,
        PeerDescriptor peer,
        IReadOnlyList<string>? regions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(peer);

        var targetUri = new Uri(
            $"{peer.Url}{context.Request.PathBase.ToUriComponent()}{context.Request.Path.ToUriComponent()}{context.Request.QueryString.ToUriComponent()}",
            UriKind.Absolute);

        if (regions is not null && context.WebSockets.IsWebSocketRequest
            && ProjectAccessPolicy.For(context).Route == "/databases/{database}/channels/socket")
        {
            return await ForwardSocketAsync(context, targetUri, regions, cancellationToken);
        }

        using var upstreamRequest = new HttpRequestMessage(new HttpMethod(context.Request.Method), targetUri);
        if (HasRequestBody(context.Request))
        {
            upstreamRequest.Content = new StreamContent(context.Request.Body);
        }

        CopyRequestHeaders(context.Request, upstreamRequest);
        upstreamRequest.Headers.TryAddWithoutValidation(DatabaseRegions.RegionHopHeader, "1");
        upstreamRequest.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _config.PeerSecretValue);
        upstreamRequest.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _config.NodeId);

        HttpResponseMessage upstreamResponse;
        try
        {
            upstreamResponse = await _http.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            return new RegionProxyTransportFailed(ex.Message);
        }
        catch (IOException ex)
        {
            return new RegionProxyTransportFailed(ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RegionProxyTransportFailed("Upstream peer timed out.");
        }

        using (upstreamResponse)
        {
            CopyResponseHeaders(upstreamResponse, context.Response, regions);
            await CopyResponseBodyAsync(upstreamResponse, context, cancellationToken);
            return new RegionProxied((int)upstreamResponse.StatusCode);
        }
    }

    public void Dispose() => _http.Dispose();

    private static void CopyRequestHeaders(HttpRequest source, HttpRequestMessage target)
    {
        var connectionTokens = CollectConnectionTokens(source.Headers);
        foreach (var header in source.Headers)
        {
            var name = header.Key;
            if (HopByHopHeaders.Contains(name)
                || SkippedRequestHeaders.Contains(name)
                || (connectionTokens is not null && connectionTokens.Contains(name)))
            {
                continue;
            }

            if (target.Headers.TryAddWithoutValidation(name, header.Value.AsEnumerable()))
            {
                continue;
            }

            target.Content?.Headers.TryAddWithoutValidation(name, header.Value.AsEnumerable());
        }
    }

    private static void CopyResponseHeaders(HttpResponseMessage upstream, HttpResponse target, IReadOnlyList<string>? regions)
    {
        target.StatusCode = (int)upstream.StatusCode;
        var connectionTokens = CollectConnectionTokens(upstream.Headers);
        foreach (var header in upstream.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key, connectionTokens))
            {
                continue;
            }

            target.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in upstream.Content.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key, connectionTokens))
            {
                continue;
            }

            target.Headers[header.Key] = header.Value.ToArray();
        }

        target.Headers.Remove("CDN-Cache-Control");
        target.Headers.Remove("Cloudflare-CDN-Cache-Control");
        target.Headers.Remove("Cache-Tag");
        if (regions is not null)
        {
            target.Headers[DatabaseRegions.RegionsHeader] = DatabaseRegions.FormatHeader(regions);
        }

        target.Headers.CacheControl = "private, no-store";
    }

    private static bool ShouldSkipResponseHeader(string name, HashSet<string>? connectionTokens) =>
        HopByHopHeaders.Contains(name)
        || SkippedResponseHeaders.Contains(name)
        || (connectionTokens is not null && connectionTokens.Contains(name));

    private static async Task CopyResponseBodyAsync(
        HttpResponseMessage upstream,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var isEventStream = upstream.Content.Headers.ContentType?.MediaType is { } mediaType
            && string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

        await using var stream = await upstream.Content.ReadAsStreamAsync(cancellationToken);
        if (!isEventStream)
        {
            await stream.CopyToAsync(context.Response.Body, cancellationToken);
            return;
        }

        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await context.Response.Body.FlushAsync(cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await context.Response.Body.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static HashSet<string>? CollectConnectionTokens(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue("Connection", out var values) || values.Count == 0)
        {
            return null;
        }

        HashSet<string>? tokens = null;
        for (var i = 0; i < values.Count; i++)
        {
            var raw = values[i];
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                tokens ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                tokens.Add(token);
            }
        }

        return tokens;
    }

    private static HashSet<string>? CollectConnectionTokens(System.Net.Http.Headers.HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Connection", out var values))
        {
            return null;
        }

        HashSet<string>? tokens = null;
        foreach (var raw in values)
        {
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                tokens ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                tokens.Add(token);
            }
        }

        return tokens;
    }
}
