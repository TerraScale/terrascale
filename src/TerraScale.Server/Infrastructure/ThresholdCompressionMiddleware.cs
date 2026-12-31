using System.Collections.Frozen;
using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;

namespace TerraScale.Server.Infrastructure;

internal enum ThresholdCompressionKind : byte
{
    None,
    Gzip,
    Brotli,
}

public sealed class ThresholdCompressionMiddleware(RequestDelegate next)
{
    public const int MinimumBytes = 4096;
    internal const int DocumentReadMinimumBytes = 352;
    private const int GzipDocumentReadMinimumBytes = 512;
    public const int CloudflareApiMinimumBytes = 65536;

    private static readonly FrozenSet<string> CompressibleMimeTypes = ResponseCompressionDefaults.MimeTypes
        .Concat(["text/event-stream", "image/svg+xml", Features.Databases.CollectionExportFormat.NdjsonContentType])
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CompressibleMimeLookup =
        CompressibleMimeTypes.GetAlternateLookup<ReadOnlySpan<char>>();

    [ThreadStatic]
    private static ThresholdCompressionFeature? spareFeature;

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var route = context.Features.Get<ParsedDatabaseRouteFeature>();
        var read = IsDocumentRead(context.Request, route);
        if (route is { IsJsonDocumentEndpoint: true }
            && HttpMethods.IsGet(context.Request.Method))
        {
            return next(context);
        }

        var kind = SelectEncoding(context, read);
        if (kind == ThresholdCompressionKind.None)
        {
            return next(context);
        }

        if (context.Features.Get<IItemsFeature>()?.Items.ContainsKey(HttpHardeningMiddleware.TranslatedHeadItemKey) == true)
        {
            context.Response.OnStarting(static state =>
            {
                var response = (HttpResponse)state;
                if (IsVaryEligibleResponse(response))
                {
                    ThresholdCompressionFeature.AppendVaryAcceptEncoding(response.Headers);
                }

                return Task.CompletedTask;
            }, context.Response);
            return next(context);
        }

        var original = context.Features.Get<IHttpResponseBodyFeature>();
        if (original is null)
        {
            return next(context);
        }

        return InvokeWithCompression(context, original, kind, read ? DocumentMinimumBytes(kind) : ResolveMinimumBytes(context));
    }

    internal static int DocumentMinimumBytes(ThresholdCompressionKind kind) =>
        kind == ThresholdCompressionKind.Gzip ? GzipDocumentReadMinimumBytes : DocumentReadMinimumBytes;

    internal static bool IsDocumentRead(HttpRequest request, ParsedDatabaseRouteFeature? route) =>
        route is { IsJsonDocumentEndpoint: true }
        && (HttpMethods.IsGet(request.Method) || (HttpMethods.IsPost(request.Method) && route.IsReadOnlyPostPath));

    internal static int ResolveMinimumBytes(HttpContext context) =>
        context.Request.Headers.ContainsKey("CF-Ray")
            && context.Features.Get<ParsedDatabaseRouteFeature>() is not { IsJsonDocumentEndpoint: true }
            && IsCloudflareApiPath(context.Request.Path)
            ? CloudflareApiMinimumBytes
            : MinimumBytes;

    internal static bool IsCompressibleMimeType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var span = contentType.AsSpan();
        var semicolon = span.IndexOf(';');
        var mime = (semicolon < 0 ? span : span[..semicolon]).Trim();
        return CompressibleMimeLookup.Contains(mime);
    }

    internal static bool IsEventStreamMimeType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var span = contentType.AsSpan();
        var semicolon = span.IndexOf(';');
        var mime = (semicolon < 0 ? span : span[..semicolon]).Trim();
        return mime.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static ThresholdCompressionFeature RentFeature(
        HttpContext context,
        IHttpResponseBodyFeature original,
        ThresholdCompressionKind kind,
        int minimumBytes)
    {
        if (spareFeature is not { } feature)
        {
            return new ThresholdCompressionFeature(context, original, kind, minimumBytes);
        }

        spareFeature = null;
        feature.Init(context, original, kind, minimumBytes);
        return feature;
    }

    private Task InvokeWithCompression(HttpContext context, IHttpResponseBodyFeature original, ThresholdCompressionKind kind, int minimumBytes)
    {
        var feature = RentFeature(context, original, kind, minimumBytes);
        context.Features.Set<IHttpResponseBodyFeature>(feature);
        Task nextTask;
        try
        {
            nextTask = next(context);
            if (nextTask.IsCompletedSuccessfully)
            {
                var finish = feature.FinishAsync(context.RequestAborted);
                if (finish.IsCompletedSuccessfully)
                {
                    context.Features.Set(original);
                    var release = ReleaseFeatureAsync(feature);
                    return release.IsCompletedSuccessfully ? Task.CompletedTask : AwaitValueTaskAsync(release);
                }

                return AwaitFinishAsync(context, original, feature, finish);
            }
        }
        catch
        {
            context.Features.Set(original);
            if (feature.TryReset())
            {
                spareFeature = feature;
            }
            else
            {
                feature.Dispose();
            }

            throw;
        }

        return AwaitCompressionAsync(context, original, feature, nextTask);
    }

    private static async Task AwaitFinishAsync(
        HttpContext context,
        IHttpResponseBodyFeature original,
        ThresholdCompressionFeature feature,
        ValueTask finish)
    {
        try
        {
            await finish;
        }
        finally
        {
            context.Features.Set(original);
            await ReleaseFeatureAsync(feature);
        }
    }

    private static async Task AwaitCompressionAsync(
        HttpContext context,
        IHttpResponseBodyFeature original,
        ThresholdCompressionFeature feature,
        Task nextTask)
    {
        try
        {
            await nextTask;
            var finish = feature.FinishAsync(context.RequestAborted);
            if (!finish.IsCompletedSuccessfully)
            {
                await finish;
            }
        }
        finally
        {
            context.Features.Set(original);
            await ReleaseFeatureAsync(feature);
        }
    }

    private static ValueTask ReleaseFeatureAsync(ThresholdCompressionFeature feature)
    {
        if (feature.TryReset())
        {
            spareFeature = feature;
            return ValueTask.CompletedTask;
        }

        return feature.DisposeAsync();
    }

    private static async Task AwaitValueTaskAsync(ValueTask pending) => await pending;

    private static bool IsVaryEligibleResponse(HttpResponse response)
    {
        var status = response.StatusCode;
        if (status < StatusCodes.Status200OK
            || status is StatusCodes.Status204NoContent or StatusCodes.Status205ResetContent or StatusCodes.Status304NotModified
            || response.Headers.ContainsKey("Content-Range"))
        {
            return false;
        }

        return IsCompressibleMimeType(response.ContentType);
    }

    internal static ThresholdCompressionKind SelectDocumentEncoding(HttpContext context) =>
        context.Features.Get<IItemsFeature>()?.Items.ContainsKey(HttpHardeningMiddleware.TranslatedHeadItemKey) == true
            ? ThresholdCompressionKind.None : SelectEncoding(context, true);

    private static ThresholdCompressionKind SelectEncoding(HttpContext context, bool documentRead)
    {
        var request = context.Request;
        var acceptEncoding = request.Headers.AcceptEncoding;
        if (acceptEncoding.Count == 0
            || HttpMethods.IsHead(request.Method)
            || (!documentRead && IsUncompressedRoute(request.Method, request.Path))
            || request.Headers.ContainsKey("Upgrade")
            || (HttpMethods.IsConnect(request.Method) && context.WebSockets.IsWebSocketRequest))
        {
            return ThresholdCompressionKind.None;
        }

        if (!IsDatastarPath(request.Path) && AcceptsEventStream(request))
        {
            return ThresholdCompressionKind.None;
        }

        var preferGzip = !documentRead && IsApiDataPath(request.Path);
        if (acceptEncoding.Count == 1 && acceptEncoding[0] is { } single && !single.Contains(';', StringComparison.Ordinal))
        {
            return SelectSimpleEncoding(single.AsSpan(), preferGzip);
        }

        double brWeight = -1;
        double gzipWeight = -1;
        double wildcardWeight = -1;
        double identityWeight = -1;
        for (var i = 0; i < acceptEncoding.Count; i++)
        {
            if (acceptEncoding[i] is { Length: > 0 } raw)
            {
                ParseAcceptEncodingHeader(raw.AsSpan(), ref brWeight, ref gzipWeight, ref wildcardWeight, ref identityWeight);
            }
        }

        var effectiveBr = brWeight >= 0 ? brWeight : wildcardWeight;
        var effectiveGzip = gzipWeight >= 0 ? gzipWeight : wildcardWeight;
        var preferredWeight = Math.Max(effectiveBr, effectiveGzip);
        if (preferredWeight <= 0 || identityWeight > preferredWeight)
        {
            return ThresholdCompressionKind.None;
        }

        return preferGzip
            ? effectiveGzip >= effectiveBr ? ThresholdCompressionKind.Gzip : ThresholdCompressionKind.Brotli
            : effectiveBr >= effectiveGzip ? ThresholdCompressionKind.Brotli : ThresholdCompressionKind.Gzip;
    }

    private static ThresholdCompressionKind SelectSimpleEncoding(ReadOnlySpan<char> header, bool preferGzip)
    {
        var fallback = ThresholdCompressionKind.None;
        if (preferGzip)
        {
            foreach (var range in header.Split(','))
            {
                var token = header[range].Trim();
                if (token.Equals("gzip", StringComparison.OrdinalIgnoreCase) || token.SequenceEqual("*"))
                {
                    return ThresholdCompressionKind.Gzip;
                }

                if (token.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    fallback = ThresholdCompressionKind.Brotli;
                }
            }

            return fallback;
        }

        foreach (var range in header.Split(','))
        {
            var token = header[range].Trim();
            if (token.Equals("br", StringComparison.OrdinalIgnoreCase) || token.SequenceEqual("*"))
            {
                return ThresholdCompressionKind.Brotli;
            }

            if (token.Equals("gzip", StringComparison.OrdinalIgnoreCase))
            {
                fallback = ThresholdCompressionKind.Gzip;
            }
        }

        return fallback;
    }

    private static void ParseAcceptEncodingHeader(
        ReadOnlySpan<char> header,
        ref double brWeight,
        ref double gzipWeight,
        ref double wildcardWeight,
        ref double identityWeight)
    {
        while (!header.IsEmpty)
        {
            var comma = header.IndexOf(',');
            var entry = (comma < 0 ? header : header[..comma]).Trim();
            header = comma < 0 ? ReadOnlySpan<char>.Empty : header[(comma + 1)..];
            if (entry.IsEmpty)
            {
                continue;
            }

            var semicolon = entry.IndexOf(';');
            var coding = (semicolon < 0 ? entry : entry[..semicolon]).Trim();
            var weight = semicolon < 0 ? 1.0 : ParseQuality(entry[(semicolon + 1)..]);
            if (weight < 0)
            {
                continue;
            }

            if (coding.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                brWeight = Math.Max(brWeight, weight);
            }
            else if (coding.Equals("gzip", StringComparison.OrdinalIgnoreCase))
            {
                gzipWeight = Math.Max(gzipWeight, weight);
            }
            else if (coding.Equals("identity", StringComparison.OrdinalIgnoreCase))
            {
                identityWeight = Math.Max(identityWeight, weight);
            }
            else if (coding.Equals("*", StringComparison.Ordinal))
            {
                wildcardWeight = Math.Max(wildcardWeight, weight);
            }
        }
    }

    private static double ParseQuality(ReadOnlySpan<char> parameters)
    {
        while (!parameters.IsEmpty)
        {
            var semicolon = parameters.IndexOf(';');
            var part = (semicolon < 0 ? parameters : parameters[..semicolon]).Trim();
            parameters = semicolon < 0 ? ReadOnlySpan<char>.Empty : parameters[(semicolon + 1)..];
            if (part.Length > 2 && (part[0] is 'q' or 'Q') && part[1] == '=')
            {
                return double.TryParse(part[2..].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
                    && parsed is >= 0 and <= 1
                        ? parsed
                        : -1;
            }
        }

        return 1.0;
    }

    private static bool IsDatastarPath(PathString path) =>
        path.StartsWithSegments("/_") || path.StartsWithSegments("/app/_");

    private static bool IsApiDataPath(PathString path)
    {
        var value = path.Value;
        return value is not null
            && (value.StartsWith("/databases/", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsCloudflareApiPath(PathString path)
    {
        var value = path.Value;
        return value is not null
            && (StartsWithSegment(value, "/databases")
                || StartsWithSegment(value, "/projects")
                || StartsWithSegment(value, "/auth")
                || StartsWithSegment(value, "/analytics")
                || StartsWithSegment(value, "/audit")
                || StartsWithSegment(value, "/billing")
                || StartsWithSegment(value, "/buckets")
                || StartsWithSegment(value, "/events")
                || StartsWithSegment(value, "/metrics")
                || StartsWithSegment(value, "/webhooks")
                || StartsWithSegment(value, "/usage")
                || StartsWithSegment(value, "/queues")
                || StartsWithSegment(value, "/queue-metrics")
                || StartsWithSegment(value, "/schema-templates")
                || StartsWithSegment(value, "/schema-rollouts"));
    }

    private static bool StartsWithSegment(string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (value.Length == prefix.Length || value[prefix.Length] == '/');

    private static bool IsUncompressedRoute(string method, PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var route = value.AsSpan().TrimEnd('/');
        if (path.StartsWithSegments("/mcp")
            || route.EndsWith("/live", StringComparison.OrdinalIgnoreCase)
            || route.EndsWith("/events", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/discovery", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/ready", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/download", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/count", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (HttpMethods.IsDelete(method) && !value.EndsWith("/bulk/delete", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.StartsWith("/buckets/", StringComparison.OrdinalIgnoreCase))
        {
            return value.IndexOf("/objects/", 8, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        if (value.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase))
        {
            var bucketsIndex = value.IndexOf("/buckets/", 9, StringComparison.OrdinalIgnoreCase);
            return bucketsIndex >= 0 && value.IndexOf("/objects/", bucketsIndex + 8, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        return false;
    }

    private static bool AcceptsEventStream(HttpRequest request)
    {
        var accept = request.Headers.Accept;
        for (var i = 0; i < accept.Count; i++)
        {
            if (accept[i] is { } value && value.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
