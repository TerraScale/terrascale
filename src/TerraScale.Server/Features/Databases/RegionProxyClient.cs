using TerraScale.Endpoints;
using System.Buffers;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct RegionProxied(int StatusCode);

public readonly record struct RegionProxyDeferred(int StatusCode);

public readonly record struct RegionProxyTransportFailed(string Reason, bool Connected);

public readonly record struct RegionProxyTimedOut(string Node, TimeSpan Limit);

public readonly union RegionProxyOutcome(RegionProxied, RegionProxyDeferred, RegionProxyTransportFailed, RegionProxyTimedOut);
public sealed partial class RegionProxyClient : IDisposable
{
    public const string NothingWrittenHeader = "X-TerraScale-Nothing-Written";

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
        DatabaseRegions.RegionsHeader,
        NothingWrittenHeader,
    };

    private readonly HttpClient _http;
    private readonly ReplicationConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RegionProxyClient> _logger;

    public RegionProxyClient(ReplicationConfig config, TimeProvider timeProvider, ILogger<RegionProxyClient> logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _timeProvider = timeProvider;
        _logger = logger;
        ReadLimit = TimeSpan.FromMilliseconds(ReadLimitMilliseconds());
        _http = InternalPeerHttpFactory.CreateClient(connectTimeout: TimeSpan.FromSeconds(5));
    }

    public TimeSpan ReadLimit { get; }

    public CancellationTokenSource? StartReadBudget(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && !HasRequestBody(request)
            ? new CancellationTokenSource(ReadLimit, _timeProvider)
            : null;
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
        CancellationToken readBudget,
        CancellationToken cancellationToken,
        bool deferRetryableUnavailable = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(peer);
        StalledWorkWatchdog.NoteForwarded(context);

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
            var body = deferRetryableUnavailable && context.Request.Body.CanSeek
                ? new LeaveOpenReadStream(context.Request.Body)
                : context.Request.Body;
            upstreamRequest.Content = new StreamContent(body);
        }

        CopyRequestHeaders(context.Request, upstreamRequest);
        upstreamRequest.Headers.TryAddWithoutValidation(DatabaseRegions.RegionHopHeader, "1");
        upstreamRequest.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _config.PeerSecretValue);
        upstreamRequest.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _config.NodeId);

        HttpResponseMessage upstreamResponse;
        using var headersWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readBudget);
        try
        {
            upstreamResponse = await _http.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, headersWait.Token);
        }
        catch (HttpRequestException ex)
        {
            return new RegionProxyTransportFailed(ex.Message, ex.HttpRequestError is not (HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError));
        }
        catch (IOException ex)
        {
            return new RegionProxyTransportFailed(ex.Message, true);
        }
        catch (OperationCanceledException) when (readBudget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogUpstreamHeadersTimedOut(_logger, peer.Node, context.Request.Method, ReadLimit.TotalSeconds);
            return new RegionProxyTimedOut(peer.Node, ReadLimit);
        }

        if (deferRetryableUnavailable
            && upstreamResponse.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable
            && HasNothingWrittenHeader(upstreamResponse))
        {
            var deferredStatus = (int)upstreamResponse.StatusCode;
            upstreamResponse.Dispose();
            return new RegionProxyDeferred(deferredStatus);
        }

        using (upstreamResponse)
        {
            CopyResponseHeaders(context, upstreamResponse, context.Response, regions);
            RequestErrorContext.MarkAnsweredElsewhere(context);
            await CopyResponseBodyAsync(upstreamResponse, context, cancellationToken);
            return new RegionProxied((int)upstreamResponse.StatusCode);
        }
    }

    public void Dispose() => _http.Dispose();

    private static long ReadLimitMilliseconds() =>
        long.TryParse(Environment.GetEnvironmentVariable("TS_REGION_PROXY_READ_LIMIT_MS"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms is >= 100 and <= 600_000
            ? ms
            : 45_000;

    [LoggerMessage(EventId = 7194, Level = LogLevel.Warning, Message = "Forwarding a {Method} read to peer {Node} stopped after {Seconds} s without response headers; the read answers 503 and may be retried")]
    private static partial void LogUpstreamHeadersTimedOut(ILogger logger, string node, string method, double seconds);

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

    private static void CopyResponseHeaders(
        HttpContext context,
        HttpResponseMessage upstream,
        HttpResponse target,
        IReadOnlyList<string>? regions)
    {
        var statusCode = (int)upstream.StatusCode;
        var preserveEdgeCache = ShouldPreserveEdgeCache(context, upstream, statusCode);
        var privateRead = statusCode == StatusCodes.Status200OK && HttpMethods.IsPost(context.Request.Method)
            && ParsedDatabaseRouteFeature.GetOrParse(context) is { IsJsonDocumentEndpoint: true, IsReadOnlyPostPath: true }
            && upstream.Headers.NonValidated.TryGetValues("Cache-Control", out var policy)
            && policy.Count == 1 && policy.ToString() == ReadCacheHeaders.PrivateReadPolicy
            && !upstream.Headers.Contains("Set-Cookie") && !upstream.Headers.Contains(ReadCacheHeaders.ReadTokenHeader);
        target.StatusCode = statusCode;
        var connectionTokens = CollectConnectionTokens(upstream.Headers);
        if (preserveEdgeCache)
        {
            target.Headers.Remove("Access-Control-Allow-Origin");
            target.Headers.Remove("Access-Control-Allow-Credentials");
            target.Headers.Remove("Access-Control-Expose-Headers");
            target.Headers.Remove("Vary");
        }

        foreach (var header in upstream.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key, connectionTokens, preserveEdgeCache))
            {
                continue;
            }

            target.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in upstream.Content.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key, connectionTokens, preserveEdgeCache))
            {
                continue;
            }

            target.Headers[header.Key] = header.Value.ToArray();
        }

        target.Headers.Remove("CDN-Cache-Control");
        if (regions is not null)
        {
            target.Headers[DatabaseRegions.RegionsHeader] = DatabaseRegions.FormatHeader(regions);
        }

        if (preserveEdgeCache)
        {
            target.Headers.Remove("Access-Control-Allow-Credentials");
            target.Headers.Remove("Vary");
            if (upstream.Headers.Vary.Contains("Accept-Encoding", StringComparer.OrdinalIgnoreCase))
            {
                target.Headers.Vary = "Accept-Encoding";
            }
            return;
        }

        target.Headers.Remove(ReadCacheHeaders.CloudflareCdnCacheControlHeader);
        target.Headers.Remove(ReadCacheHeaders.CacheTagHeader);
        target.Headers.CacheControl = "private, no-store";
        if (privateRead)
        {
            ReadCacheHeaders.AllowPrivateCache(context);
        }
    }

    private static bool ShouldPreserveEdgeCache(HttpContext context, HttpResponseMessage upstream, int statusCode)
    {
        if (statusCode is not (StatusCodes.Status200OK or StatusCodes.Status304NotModified)
            || !ParsedDatabaseRouteFeature.IsEligibleEdgeRead(context)
            || ParsedDatabaseRouteFeature.GetOrParse(context) is not { HasProjectId: true }
            || HasBookmarkHeader(context.Request))
        {
            return false;
        }

        if (upstream.Headers.Contains(ReadCacheHeaders.ReadTokenHeader)
            || upstream.Headers.Contains("Set-Cookie"))
        {
            return false;
        }

        return upstream.Headers.TryGetValues(ReadCacheHeaders.CloudflareCdnCacheControlHeader, out var values)
            && values.Any(static value => !string.IsNullOrWhiteSpace(value));
    }

    private static bool HasBookmarkHeader(HttpRequest request) =>
        request.Headers.TryGetValue(ReadCacheHeaders.BookmarkHeader, out var values)
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values.Count == 1 ? values[0] : values.ToString());

    private static bool ShouldSkipResponseHeader(string name, HashSet<string>? connectionTokens, bool preserveEdgeCache) =>
        HopByHopHeaders.Contains(name)
        || SkippedResponseHeaders.Contains(name)
        || (!preserveEdgeCache
            && (string.Equals(name, ReadCacheHeaders.CloudflareCdnCacheControlHeader, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ReadCacheHeaders.CacheTagHeader, StringComparison.OrdinalIgnoreCase)))
        || (connectionTokens is not null && connectionTokens.Contains(name));

    private async Task CopyResponseBodyAsync(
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

        context.Response.Headers.CacheControl = "private, no-store, no-transform";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        if (!await WriteStreamAsync(context, ReadOnlyMemory<byte>.Empty, cancellationToken))
        {
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0 || !await WriteStreamAsync(context, buffer.AsMemory(0, read), cancellationToken))
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask<bool> WriteStreamAsync(HttpContext context, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30), _timeProvider);
        using var write = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            if (!data.IsEmpty)
            {
                await context.Response.Body.WriteAsync(data, write.Token);
            }

            await context.Response.Body.FlushAsync(write.Token);
            return true;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            context.Abort();
            return false;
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

    private static bool HasNothingWrittenHeader(HttpResponseMessage response) =>
        response.Headers.TryGetValues(NothingWrittenHeader, out var values)
        && values.Any(static value => string.Equals(value, "1", StringComparison.Ordinal));

    private sealed class LeaveOpenReadStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override int ReadByte() => inner.ReadByte();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void CopyTo(Stream destination, int bufferSize) => inner.CopyTo(destination, bufferSize);
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => inner.CopyToAsync(destination, bufferSize, cancellationToken);
        protected override void Dispose(bool disposing) => base.Dispose(disposing);
        public override ValueTask DisposeAsync() => base.DisposeAsync();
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
