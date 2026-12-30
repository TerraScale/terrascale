using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge;

internal static class AppEdgeResponse
{
    private const int CompressionMinimumBytes = ThresholdCompressionMiddleware.MinimumBytes;

    internal static bool HasDirective(JsonElement meta, out JsonElement directive, out string? kind)
    {
        directive = default;
        kind = null;
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("directive", out var element)
            || element.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        directive = element;
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("kind", out var kindEl)
            && kindEl.ValueKind == JsonValueKind.String)
        {
            kind = kindEl.GetString();
        }

        return true;
    }

    internal static bool TryReadStatus(JsonElement meta, out int status)
    {
        status = StatusCodes.Status200OK;
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!meta.TryGetProperty("status", out var statusEl) || statusEl.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        return statusEl.ValueKind == JsonValueKind.Number
            && statusEl.TryGetInt32(out status)
            && status is >= StatusCodes.Status200OK and <= 599;
    }

    internal static async ValueTask WriteGuestOutputAsync(
        AppEdgeRequest request,
        AppCallOutput output,
        bool publicUrlIsHttps,
        CancellationToken cancellationToken)
    {
        var context = request.Http;
        if (output.Body.Length > AppPlatformLimits.MaxResponseBytes)
        {
            await WriteErrorAsync(context, HostingError.Failed(), publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryReadStatus(output.Meta, out var status))
        {
            await WriteErrorAsync(context, HostingError.Failed(), publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
            return;
        }

        var anyCookies = false;
        if (output.Meta.TryGetProperty("cookies", out var cookiesEl) && cookiesEl.ValueKind != JsonValueKind.Null)
        {
            if (!AppEdgeHeaders.TryApplyGuestCookies(request, cookiesEl, out anyCookies))
            {
                await WriteErrorAsync(context, HostingError.Failed(), publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (output.Meta.TryGetProperty("headers", out var headersEl) && headersEl.ValueKind != JsonValueKind.Null)
        {
            if (!AppEdgeHeaders.TryApplyGuestHeaders(request, headersEl, status, anyCookies, out _))
            {
                context.Response.Headers.Clear();
                await WriteErrorAsync(context, HostingError.Failed(), publicUrlIsHttps, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var response = context.Response;
        response.StatusCode = status;
        AppEdgeHeaders.ApplyFinalSecurityHeaders(context, publicUrlIsHttps, request.User is not null);

        var bodylessStatus = status is StatusCodes.Status204NoContent
            or StatusCodes.Status205ResetContent
            or StatusCodes.Status304NotModified;
        if (bodylessStatus)
        {
            return;
        }

        if (output.Body.Length > 0 && string.IsNullOrEmpty(response.ContentType))
        {
            response.ContentType = "application/octet-stream";
        }

        if (HttpMethods.IsHead(context.Request.Method))
        {
            response.ContentLength = output.Body.Length;
            return;
        }

        response.ContentLength = output.Body.Length;
        if (output.Body.Length > 0)
        {
            await response.Body.WriteAsync(output.Body, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async ValueTask WriteErrorAsync(
        HttpContext context,
        HostingError error,
        bool publicUrlIsHttps,
        CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        var status = error.Status is >= 400 and <= 599 ? error.Status : StatusCodes.Status502BadGateway;
        var code = string.IsNullOrWhiteSpace(error.Code) ? "app_failed" : error.Code;
        var message = PublicMessage(status, code);
        var requestId = AppEdgeHeaders.EnsureRequestId(context);

        context.Response.StatusCode = status;
        AppEdgeHeaders.ApplyErrorSecurityHeaders(context, publicUrlIsHttps);
        if (code == "app_busy")
        {
            context.Response.Headers.RetryAfter = "1";
        }


        if (AcceptsHtml(context.Request))
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            var title = WebUtility.HtmlEncode(TitleForStatus(status));
            var safeMessage = WebUtility.HtmlEncode(message);
            var safeId = WebUtility.HtmlEncode(requestId);
            var html = string.Create(
                CultureInfo.InvariantCulture,
                $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>{status} {title}</title></head><body><main><h1>{status} {title}</h1><p>{safeMessage}</p><p>Request ID: {safeId}</p></main></body></html>");
            var bytes = Encoding.UTF8.GetBytes(html);
            context.Response.ContentLength = bytes.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                await context.Response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new { code, message, requestId },
            HostingJson.Options);
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = payload.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static ThresholdCompressionKind SelectCompression(HttpContext context)
    {
        var request = context.Request;
        if (request.Headers.AcceptEncoding.Count == 0
            || HttpMethods.IsHead(request.Method)
            || request.Headers.ContainsKey("Upgrade")
            || (HttpMethods.IsConnect(request.Method) && context.WebSockets.IsWebSocketRequest)
            || AcceptsEventStream(request))
        {
            return ThresholdCompressionKind.None;
        }

        double brWeight = -1;
        double gzipWeight = -1;
        double wildcardWeight = -1;
        double identityWeight = -1;

        for (var i = 0; i < request.Headers.AcceptEncoding.Count; i++)
        {
            if (request.Headers.AcceptEncoding[i] is { Length: > 0 } raw)
            {
                ParseAcceptEncoding(raw.AsSpan(), ref brWeight, ref gzipWeight, ref wildcardWeight, ref identityWeight);
            }
        }

        var effectiveBr = brWeight >= 0 ? brWeight : wildcardWeight;
        var effectiveGzip = gzipWeight >= 0 ? gzipWeight : wildcardWeight;
        var best = Math.Max(effectiveBr, effectiveGzip);
        if (best <= 0 || identityWeight > best)
        {
            return ThresholdCompressionKind.None;
        }

        return effectiveBr >= effectiveGzip ? ThresholdCompressionKind.Brotli : ThresholdCompressionKind.Gzip;
    }

    internal static AppEdgeCompressionFeature? TryAttachCompression(HttpContext context)
    {
        var kind = SelectCompression(context);
        if (kind == ThresholdCompressionKind.None)
        {
            return null;
        }

        var original = context.Features.Get<IHttpResponseBodyFeature>();
        if (original is null)
        {
            return null;
        }

        var feature = new AppEdgeCompressionFeature(context, original, kind, CompressionMinimumBytes);
        context.Features.Set<IHttpResponseBodyFeature>(feature);
        return feature;
    }

    private static bool AcceptsHtml(HttpRequest request)
    {
        if (string.Equals(request.Headers["Sec-Fetch-Mode"], "navigate", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var accept = request.Headers.Accept;
        for (var i = 0; i < accept.Count; i++)
        {
            if (accept[i] is { } value && value.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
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

    private static void ParseAcceptEncoding(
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

            var semi = entry.IndexOf(';');
            var coding = (semi < 0 ? entry : entry[..semi]).Trim();
            var weight = semi < 0 ? 1.0 : ParseQuality(entry[(semi + 1)..]);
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
            var semi = parameters.IndexOf(';');
            var part = (semi < 0 ? parameters : parameters[..semi]).Trim();
            parameters = semi < 0 ? ReadOnlySpan<char>.Empty : parameters[(semi + 1)..];
            if (part.Length > 2 && part[0] is 'q' or 'Q' && part[1] == '=')
            {
                return double.TryParse(part[2..].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
                    && parsed is >= 0 and <= 1
                        ? parsed
                        : -1;
            }
        }

        return 1.0;
    }

    private static string TitleForStatus(int status) => status switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        402 => "Payment Required",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        409 => "Conflict",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Error",
    };

    private static string PublicMessage(int status, string code) => (status, code) switch
    {
        (_, "app_timeout") => "The application did not finish before the deadline.",
        (_, "app_busy") => "Application capacity is temporarily unavailable. Try again shortly.",
        (_, "app_redeploy_required") => "This application must be redeployed before it can serve requests.",
        (_, "plan_limit_exceeded") => "This project has reached its monthly request limit.",
        (_, "rate_limited") => "Too many requests. Try again later.",
        (400, _) => "Check your request and try again.",
        (401, _) => "Sign in to continue.",
        (402, _) => "Plan limit reached.",
        (403, _) => "Access denied.",
        (404, _) => "The requested resource was not found.",
        (405, _) => "That method is not allowed here.",
        (408, _) => "The request body was not received in time.",
        (409, _) => "The request conflicted with the current state.",
        (413, _) => "The request body exceeds the maximum allowed size.",
        (415, _) => "Unsupported media type.",
        (429, _) => "Too many requests. Try again later.",
        (503, _) => "The service is temporarily unavailable. Try again shortly.",
        (504, _) => "The application timed out.",
        _ => "The application could not complete the request.",
    };
}
