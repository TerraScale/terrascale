using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Server.Features.Hosting.Observe.Analytics;

namespace TerraScale.Server.Features.Hosting.Observe.Browser;

internal sealed class AppObserveBrowserStage(
    AppAnalyticsAggregator aggregator,
    AppAnalyticsKeyStore keyStore,
    AppObserveRateLimiter rateLimiter,
    TimeProvider timeProvider,
    IAppBrowserErrorSink? browserErrors = null,
    ServerConfig? serverConfig = null) : IAppEdgeStage
{
    public const int StageOrder = 6;

    private readonly bool _requireHttps = serverConfig?.PublicUrlIsHttps ?? false;

    public int Order => StageOrder;

    public async ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        var path = request.Path;
        if (!string.Equals(path, AppObserveScript.ScriptPath, StringComparison.Ordinal)
            && !string.Equals(path, AppObserveScript.IngestPath, StringComparison.Ordinal))
        {
            return false;
        }

        var obs = request.Manifest.Observability;
        var browserOn = obs?.Browser ?? false;
        var analyticsOn = obs?.Analytics ?? false;
        if (!browserOn && !analyticsOn)
        {
            request.Http.Response.StatusCode = StatusCodes.Status404NotFound;
            request.Http.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return true;
        }

        if (string.Equals(path, AppObserveScript.ScriptPath, StringComparison.Ordinal))
        {
            await ServeScriptAsync(request.Http, cancellationToken).ConfigureAwait(false);
            return true;
        }

        await IngestAsync(request, browserOn, analyticsOn, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async ValueTask ServeScriptAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            http.Response.Headers[HeaderNames.Allow] = "GET, HEAD";
            return;
        }

        http.Response.Headers[HeaderNames.CacheControl] = "public, max-age=3600";
        http.Response.Headers[HeaderNames.ETag] = AppObserveScript.ETag;
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        http.Response.Headers[HeaderNames.ContentType] = AppObserveScript.ContentType;

        if (http.Request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var inm)
            && string.Equals(inm.ToString().Trim(), AppObserveScript.ETag, StringComparison.Ordinal))
        {
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentLength = AppObserveScript.Bytes.Length;
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await http.Response.Body.WriteAsync(AppObserveScript.Bytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask IngestAsync(AppEdgeRequest request, bool browserOn, bool analyticsOn, CancellationToken cancellationToken)
    {
        var http = request.Http;
        http.Response.Headers[HeaderNames.CacheControl] = "no-store";
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";

        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            http.Response.Headers[HeaderNames.Allow] = "POST";
            return;
        }

        if (!IsAllowedOrigin(http.Request, request.Host, _requireHttps))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!IsAllowedContentType(http.Request.ContentType))
        {
            http.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        var clientIp = AppEdgeHeaders.NormalizeClientIp(http.Connection.RemoteIpAddress);
        if (!rateLimiter.TryAcquire(request.Key, clientIp, out var retryAfter))
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            http.Response.Headers[HeaderNames.RetryAfter] = retryAfter.ToString(CultureInfo.InvariantCulture);
            return;
        }

        if (http.Request.ContentLength is { } len && len > AppObserveBeaconParser.MaxBodyBytes)
        {
            http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        if (AppAnalyticsPrivacy.HasDoNotTrackOrGpc(http.Request))
        {
            aggregator.RecordDntDropped();
            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var userAgent = http.Request.Headers.UserAgent.ToString();
        if (AppAnalyticsPrivacy.IsBotUserAgent(userAgent))
        {
            aggregator.RecordBotDropped();
            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var (tooLarge, body) = await ReadBoundedBodyAsync(http.Request.Body, cancellationToken).ConfigureAwait(false);
        if (tooLarge)
        {
            http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var parsedOutcome = AppObserveBeaconParser.Parse(body);
        AppParsedBeacon beacon;
        if (parsedOutcome is AppParsedBeacon ok)
        {
            beacon = ok;
        }
        else
        {
            http.Response.StatusCode = parsedOutcome switch
            {
                AppBeaconRejected rejected => rejected.StatusCode,
                AppParsedBeacon => StatusCodes.Status400BadRequest,
            };
            return;
        }

        var now = timeProvider.GetUtcNow();
        var day = AppAnalyticsWindow.FormatDay(now);
        var timestampMs = now.ToUnixTimeMilliseconds();
        var country = AppAnalyticsPrivacy.ReadCountry(http.Request);
        var device = AppAnalyticsPrivacy.ClassifyDevice(userAgent);
        var tenantId = request.Tenant?.Id;

        ulong visitorHash = 0;
        var hasVisitor = false;
        if (analyticsOn)
        {
            Span<byte> keyBytes = stackalloc byte[32];
            if (keyStore.TryGetCachedKey(day, keyBytes))
            {
                visitorHash = AppAnalyticsPrivacy.ComputeVisitorHash(keyBytes, request.Key.ProjectId, request.Key.Name, tenantId, clientIp, userAgent);
                hasVisitor = visitorHash != 0;
                CryptographicOperations.ZeroMemory(keyBytes);
            }
            else
            {
                var keyOutcome = await keyStore.GetOrCreateKeyAsync(day, cancellationToken).ConfigureAwait(false);
                if (keyOutcome is AppAnalyticsKeyValue loaded)
                {
                    visitorHash = AppAnalyticsPrivacy.ComputeVisitorHash(loaded.Key, request.Key.ProjectId, request.Key.Name, tenantId, clientIp, userAgent);
                    hasVisitor = visitorHash != 0;
                    CryptographicOperations.ZeroMemory(loaded.Key);
                }
            }
        }

        for (var i = 0; i < beacon.Events.Count; i++)
        {
            var ev = beacon.Events[i];
            switch (ev.Type)
            {
                case "pv" when analyticsOn:
                    aggregator.TryEnqueue(new AppAnalyticsIngestItem(
                        AppAnalyticsEventKind.PageView,
                        request.Key,
                        day,
                        timestampMs,
                        visitorHash,
                        hasVisitor,
                        AppAnalyticsPrivacy.NormalizePath(ev.Path),
                        AppAnalyticsPrivacy.ExtractReferrerHost(ev.Referrer, request.Host),
                        AppAnalyticsPrivacy.ExtractCampaignKey(ev.Query),
                        country,
                        device,
                        0,
                        null,
                        null,
                        null,
                        null,
                        null));
                    break;
                case "lv" when analyticsOn:
                    aggregator.TryEnqueue(new AppAnalyticsIngestItem(
                        AppAnalyticsEventKind.Leave,
                        request.Key,
                        day,
                        timestampMs,
                        visitorHash,
                        hasVisitor,
                        AppAnalyticsPrivacy.NormalizePath(ev.Path),
                        null,
                        null,
                        null,
                        null,
                        ev.DurationMs,
                        null,
                        null,
                        null,
                        null,
                        null));
                    break;
                case "vt" when analyticsOn:
                    aggregator.TryEnqueue(new AppAnalyticsIngestItem(
                        AppAnalyticsEventKind.Vitals,
                        request.Key,
                        day,
                        timestampMs,
                        visitorHash,
                        hasVisitor,
                        ev.Path is null ? null : AppAnalyticsPrivacy.NormalizePath(ev.Path),
                        null,
                        null,
                        null,
                        null,
                        0,
                        ev.LcpMs,
                        ev.InpMs,
                        ev.Cls,
                        null,
                        null));
                    break;
                case "ev" when analyticsOn:
                    aggregator.TryEnqueue(new AppAnalyticsIngestItem(
                        AppAnalyticsEventKind.CustomEvent,
                        request.Key,
                        day,
                        timestampMs,
                        visitorHash,
                        hasVisitor,
                        null,
                        null,
                        null,
                        null,
                        null,
                        0,
                        null,
                        null,
                        null,
                        ev.EventName,
                        ev.Properties));
                    break;
                case "er" when browserOn && browserErrors is not null:
                    browserErrors.RecordBrowserError(new AppBrowserError(
                        request.Key,
                        request.Release.Release.Version,
                        tenantId,
                        AppLogScrubber.SanitizeMessage(ev.ErrorType ?? "Error", 64),
                        AppLogScrubber.SanitizeMessage(ev.ErrorMessage ?? "Error", 1024),
                        ev.ErrorStack is null ? null : AppLogScrubber.SanitizeMessage(ev.ErrorStack, 2048),
                        ev.SourceFile is null ? null : AppLogScrubber.SanitizeMessage(ev.SourceFile, 256),
                        ev.Line,
                        ev.Column,
                        AppAnalyticsPrivacy.NormalizePath(ev.Path),
                        ev.UnhandledRejection,
                        now));
                    break;
            }
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    internal static bool IsAllowedOrigin(HttpRequest request, string expectedHost, bool requireHttps)
    {
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSite))
        {
            var site = fetchSite.ToString().Trim();
            if (site.Length > 0
                && !string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(site, "none", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (request.Headers.TryGetValue(HeaderNames.Origin, out var originHeader) && originHeader.Count > 0)
        {
            var origin = originHeader.ToString().Trim();
            if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
            {
                return false;
            }

            if (requireHttps && !string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(originUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return HostMatches(originUri, expectedHost, request.Host);
        }

        if (request.Headers.TryGetValue(HeaderNames.Referer, out var refererHeader) && refererHeader.Count > 0)
        {
            if (!Uri.TryCreate(refererHeader.ToString().Trim(), UriKind.Absolute, out var refererUri))
            {
                return false;
            }

            return refererUri.Scheme is "http" or "https" && (!requireHttps || refererUri.Scheme == "https")
                && HostMatches(refererUri, expectedHost, request.Host);
        }

        return false;
    }

    private static bool HostMatches(Uri uri, string expectedHost, HostString requestHost)
    {
        var reqHost = requestHost.Host;
        var targetHost = !string.IsNullOrWhiteSpace(expectedHost) ? StripPort(expectedHost) : reqHost;
        if (!string.Equals(uri.Host, targetHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (requestHost.Port is { } reqPort)
        {
            return uri.Port == reqPort;
        }

        return true;
    }

    private static string StripPort(string host)
    {
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            return close > 0 ? host[..(close + 1)] : host;
        }

        var colon = host.IndexOf(':');
        return colon > 0 ? host[..colon] : host;
    }

    private static bool IsAllowedContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var semi = contentType.IndexOf(';');
        var media = (semi >= 0 ? contentType.AsSpan(0, semi) : contentType.AsSpan()).Trim();
        return media.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || media.Equals("text/plain", StringComparison.OrdinalIgnoreCase);
    }

    private static async ValueTask<(bool TooLarge, ReadOnlyMemory<byte> Body)> ReadBoundedBodyAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        var chunk = ArrayPool<byte>.Shared.Rent(2048);
        try
        {
            while (true)
            {
                var remaining = AppObserveBeaconParser.MaxBodyBytes + 1 - buffer.WrittenCount;
                var toRead = Math.Min(chunk.Length, remaining);
                var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (buffer.WrittenCount + read > AppObserveBeaconParser.MaxBodyBytes)
                {
                    return (true, ReadOnlyMemory<byte>.Empty);
                }

                buffer.Write(chunk.AsSpan(0, read));
            }

            return (false, buffer.WrittenMemory.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }
}
