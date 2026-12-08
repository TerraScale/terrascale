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

    private static readonly FrozenSet<string> CompressibleMimeTypes = ResponseCompressionDefaults.MimeTypes
        .Concat(["text/event-stream", "image/svg+xml"])
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CompressibleMimeLookup =
        CompressibleMimeTypes.GetAlternateLookup<ReadOnlySpan<char>>();

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var kind = SelectEncoding(context);
        if (kind == ThresholdCompressionKind.None)
        {
            return next(context);
        }

        var original = context.Features.Get<IHttpResponseBodyFeature>();
        if (original is null)
        {
            return next(context);
        }

        return InvokeWithCompressionAsync(context, original, kind);
    }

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

    private async Task InvokeWithCompressionAsync(HttpContext context, IHttpResponseBodyFeature original, ThresholdCompressionKind kind)
    {
        await using var feature = new ThresholdCompressionFeature(context, original, kind);
        context.Features.Set<IHttpResponseBodyFeature>(feature);
        try
        {
            await next(context);
            var finish = feature.FinishAsync(context.RequestAborted);
            if (!finish.IsCompletedSuccessfully)
            {
                await finish;
            }
        }
        finally
        {
            context.Features.Set(original);
        }
    }

    private static ThresholdCompressionKind SelectEncoding(HttpContext context)
    {
        var request = context.Request;
        var acceptEncoding = request.Headers.AcceptEncoding;
        if (acceptEncoding.Count == 0
            || HttpMethods.IsHead(request.Method)
            || IsUncompressedRoute(request.Path)
            || request.Headers.ContainsKey("Upgrade")
            || (HttpMethods.IsConnect(request.Method) && context.WebSockets.IsWebSocketRequest))
        {
            return ThresholdCompressionKind.None;
        }

        var preferBrotli = IsDatastarPath(request.Path);
        if (!preferBrotli && AcceptsEventStream(request))
        {
            return ThresholdCompressionKind.None;
        }
        if (acceptEncoding.Count == 1 && acceptEncoding[0] is { } single && !single.Contains(';', StringComparison.Ordinal))
        {
            return SelectSimpleEncoding(single.AsSpan(), preferBrotli);
        }

        double brWeight = -1;
        double gzipWeight = -1;
        double wildcardWeight = -1;
        for (var i = 0; i < acceptEncoding.Count; i++)
        {
            if (acceptEncoding[i] is { Length: > 0 } raw)
            {
                ParseAcceptEncodingHeader(raw.AsSpan(), ref brWeight, ref gzipWeight, ref wildcardWeight);
            }
        }

        var effectiveBr = brWeight >= 0 ? brWeight : wildcardWeight;
        var effectiveGzip = gzipWeight >= 0 ? gzipWeight : wildcardWeight;
        if (effectiveBr <= 0 && effectiveGzip <= 0)
        {
            return ThresholdCompressionKind.None;
        }

        if (preferBrotli)
        {
            return effectiveBr >= effectiveGzip ? ThresholdCompressionKind.Brotli : ThresholdCompressionKind.Gzip;
        }

        return effectiveGzip >= effectiveBr ? ThresholdCompressionKind.Gzip : ThresholdCompressionKind.Brotli;
    }

    private static ThresholdCompressionKind SelectSimpleEncoding(ReadOnlySpan<char> header, bool preferBrotli)
    {
        var hasBr = false;
        var hasGzip = false;
        var hasWildcard = false;
        while (!header.IsEmpty)
        {
            var comma = header.IndexOf(',');
            var token = (comma < 0 ? header : header[..comma]).Trim();
            header = comma < 0 ? ReadOnlySpan<char>.Empty : header[(comma + 1)..];
            if (token.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                if (preferBrotli)
                {
                    return ThresholdCompressionKind.Brotli;
                }

                hasBr = true;
            }
            else if (token.Equals("gzip", StringComparison.OrdinalIgnoreCase))
            {
                if (!preferBrotli)
                {
                    return ThresholdCompressionKind.Gzip;
                }

                hasGzip = true;
            }
            else if (token.Equals("*", StringComparison.Ordinal))
            {
                hasWildcard = true;
            }
        }

        if (preferBrotli)
        {
            return hasGzip || hasWildcard ? ThresholdCompressionKind.Gzip : ThresholdCompressionKind.None;
        }

        if (hasBr)
        {
            return ThresholdCompressionKind.Brotli;
        }

        return hasWildcard ? ThresholdCompressionKind.Gzip : ThresholdCompressionKind.None;
    }

    private static void ParseAcceptEncodingHeader(
        ReadOnlySpan<char> header,
        ref double brWeight,
        ref double gzipWeight,
        ref double wildcardWeight)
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

    private static bool IsDatastarPath(PathString path)
    {
        var value = path.Value;
        return value is not null
            && value.Length >= 2
            && value[0] == '/'
            && value[1] == '_'
            && (value.Length == 2 || value[2] == '/');
    }

    private static bool IsUncompressedRoute(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (value.Equals("/discovery", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/ready", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/download", StringComparison.OrdinalIgnoreCase))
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
