using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TerraScale.Endpoints;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge;

internal static partial class AppEdgeHeaders
{
    internal const string HttpsSessionCookie = AppWeb.HttpsSessionCookie;
    internal const string LocalSessionCookie = AppWeb.LocalSessionCookie;
    internal const string SecureSessionCookie = "__Secure-ts-app";
    internal const string HttpsPreviewCookie = "__Host-ts-preview";
    internal const string LocalPreviewCookie = "ts-local-preview";
    internal const string PreviewRobotsHeader = "X-Robots-Tag";
    internal const string PreviewRobotsValue = "noindex, nofollow, noarchive";

    private static readonly object PreviewRequestItemKey = new();

    internal const int MaxResponseHeaders = 128;
    internal const int MaxHeaderNameLength = 128;
    internal const int MaxHeaderValueLength = 8192;
    internal const int MaxTotalHeaderBytes = 65536;
    internal const int MaxResponseCookies = 20;
    internal const int MaxCookieNameLength = 256;
    internal const int MaxCookieValueLength = 4096;
    internal const int MaxCookiePathLength = 1024;
    internal const int MaxCookieMaxAgeSeconds = 400 * 86400;

    private const string HstsValue = "max-age=31536000; includeSubDomains; preload";
    private const string DefaultReferrerPolicy = "strict-origin-when-cross-origin";
    private const string DefaultPermissionsPolicy = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    private const string DefaultCoop = "same-origin-allow-popups";
    private const string DefaultCorp = "same-origin";
    private const string DefaultFrameOptions = "DENY";
    private const string DefaultFrameAncestors = "frame-ancestors 'none'";

    private static readonly SearchValues<char> TokenChars = SearchValues.Create(
        "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    private static readonly FrozenSet<string> HopByHopHeaders = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "connection",
        "keep-alive",
        "proxy-authenticate",
        "proxy-authorization",
        "proxy-connection",
        "te",
        "trailer",
        "transfer-encoding",
        "upgrade");

    private static readonly FrozenSet<string> DroppedResponseHeaders = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "connection",
        "keep-alive",
        "proxy-authenticate",
        "proxy-authorization",
        "proxy-connection",
        "te",
        "trailer",
        "transfer-encoding",
        "upgrade",
        "content-length",
        "set-cookie",
        "host",
        "server",
        "date",
        "alt-svc",
        "clear-site-data",
        "strict-transport-security",
        "x-content-type-options",
        "x-request-id",
        "x-app-version");

    private static readonly FrozenSet<string> SafeReferrerPolicies = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "no-referrer",
        "no-referrer-when-downgrade",
        "origin",
        "origin-when-cross-origin",
        "same-origin",
        "strict-origin",
        "strict-origin-when-cross-origin");

    private static readonly FrozenSet<string> SafeCoopValues = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "same-origin",
        "same-origin-allow-popups");

    private static readonly FrozenSet<string> SafeCorpValues = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "same-origin",
        "same-site",
        "cross-origin");

    private static readonly FrozenSet<string> SafeFrameOptions = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "DENY",
        "SAMEORIGIN");

    internal static void MarkPreviewRequest(HttpContext context)
    {
        context.Items[PreviewRequestItemKey] = true;
        if (!context.Response.HasStarted)
        {
            context.Response.Headers[PreviewRobotsHeader] = PreviewRobotsValue;
        }
    }

    internal static bool IsPreviewRequest(HttpContext context) =>
        context.Items.ContainsKey(PreviewRequestItemKey);

    internal static bool IsObservabilityPath(string path) =>
        string.Equals(path, "/_ts/o.js", StringComparison.Ordinal)
        || string.Equals(path, "/_ts/o", StringComparison.Ordinal);

    internal static string ResolveTraceId(HttpContext? context)
    {
        if (context is not null && context.Request.Headers.TryGetValue("traceparent", out var values))
        {
            for (var i = 0; i < values.Count; i++)
            {
                if (TryParseTraceparent(values[i], out var traceId))
                {
                    return traceId;
                }
            }
        }

        return RandomNumberGenerator.GetHexString(32, lowercase: true);
    }

    internal static bool TryParseTraceparent(string? raw, out string traceId)
    {
        traceId = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var span = raw.AsSpan().Trim();
        if (span.Length != 55 || span[2] != '-' || span[35] != '-' || span[52] != '-')
        {
            return false;
        }

        if (span[0] == 'f' && span[1] == 'f')
        {
            return false;
        }

        if (!IsLowerHex(span[..2]) || !IsLowerHex(span.Slice(3, 32)) || !IsLowerHex(span.Slice(36, 16)) || !IsLowerHex(span.Slice(53, 2)))
        {
            return false;
        }

        var traceSpan = span.Slice(3, 32);
        var spanId = span.Slice(36, 16);
        if (IsAllZero(traceSpan) || IsAllZero(spanId))
        {
            return false;
        }

        traceId = traceSpan.ToString();
        return true;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllZero(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '0')
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsHostOwnedPath(string path) =>
        MatchesSegment(path, "/_auth") || MatchesSegment(path, "/_pay");

    internal static string EnsureRequestId(HttpContext context)
    {
        var id = context.TraceIdentifier;
        if (string.IsNullOrWhiteSpace(id))
        {
            id = Guid.NewGuid().ToString("N");
            context.TraceIdentifier = id;
        }

        if (!context.Response.HasStarted)
        {
            context.Response.Headers[RequestIdentity.Header] = id;
        }

        return id;
    }

    internal static void ExtractGuestHeadersAndCookies(
        HttpContext context,
        string resolvedHost,
        out List<string[]> headers,
        out Dictionary<string, string> cookies)
    {
        var request = context.Request;
        headers = new List<string[]>(request.Headers.Count + 2);
        cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        var sanitizedCookiePairs = new List<string>();
        var connectionTokens = ParseConnectionTokens(request.Headers.Connection);

        foreach (var rawCookieHeader in request.Headers.Cookie)
        {
            if (string.IsNullOrEmpty(rawCookieHeader))
            {
                continue;
            }

            foreach (var (name, value) in EnumerateCookieHeader(rawCookieHeader))
            {
                if (IsReservedCookieName(name))
                {
                    continue;
                }

                if (cookies.TryAdd(name, value))
                {
                    sanitizedCookiePairs.Add(string.Concat(name, "=", value));
                }
            }
        }

        foreach (var pair in request.Headers)
        {
            var lower = pair.Key.ToLowerInvariant();
            if (lower is "cookie" or "host" or "x-request-id"
                or "forwarded" or "x-real-ip" or "x-client-ip" or "true-client-ip" or "via"
                || lower.StartsWith("x-forwarded-", StringComparison.Ordinal)
                || lower.StartsWith("cf-", StringComparison.Ordinal)
                || HopByHopHeaders.Contains(lower)
                || (connectionTokens is not null && connectionTokens.Contains(lower))
                || lower.StartsWith("x-ts-", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var value in pair.Value)
            {
                if (value is not null)
                {
                    headers.Add([lower, value]);
                }
            }
        }

        headers.Add(["host", resolvedHost]);
        headers.Add(["x-request-id", EnsureRequestId(context)]);
        if (sanitizedCookiePairs.Count > 0)
        {
            headers.Add(["cookie", string.Join("; ", sanitizedCookiePairs)]);
        }
    }

    internal static string NormalizeClientIp(IPAddress? address) =>
        address is null
            ? string.Empty
            : address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();

    internal static void ApplyGuestCorsHeaders(HttpResponse response, JsonElement meta)
    {
        if (!meta.TryGetProperty("headers", out var headers) || headers.ValueKind != JsonValueKind.Array
            || headers.GetArrayLength() > MaxResponseHeaders)
        {
            return;
        }

        foreach (var entry in headers.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Array && entry.GetArrayLength() == 2
                && entry[0].ValueKind == JsonValueKind.String && entry[1].ValueKind == JsonValueKind.String
                && entry[0].GetString() is { } name && entry[1].GetString() is { } value
                && name.ToLowerInvariant() is "access-control-allow-origin" or "access-control-expose-headers" or "access-control-allow-credentials" or "vary"
                && IsValidHeaderValue(value))
            {
                response.Headers[name] = value;
            }
        }
    }

    internal static bool TryApplyGuestHeaders(
        AppEdgeRequest request,
        JsonElement headersElement,
        int statusCode,
        bool hasCookies,
        out bool setCacheControl)
    {
        setCacheControl = false;
        if (headersElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var count = headersElement.GetArrayLength();
        if (count > MaxResponseHeaders)
        {
            return false;
        }

        var responseHeaders = request.Http.Response.Headers;
        var parsed = new List<(string Name, string Value)>(count);
        HashSet<string>? connectionTokens = null;
        var totalBytes = 0;

        foreach (var entry in headersElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() != 2)
            {
                return false;
            }

            var nameEl = entry[0];
            var valueEl = entry[1];
            if (nameEl.ValueKind != JsonValueKind.String || valueEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var name = nameEl.GetString()!;
            var value = valueEl.GetString()!;
            if (!IsValidHeaderName(name) || !IsValidHeaderValue(value))
            {
                return false;
            }

            totalBytes += name.Length + value.Length;
            if (totalBytes > MaxTotalHeaderBytes)
            {
                return false;
            }

            if (string.Equals(name, "connection", StringComparison.OrdinalIgnoreCase))
            {
                connectionTokens = MergeConnectionTokens(connectionTokens, value);
                continue;
            }

            parsed.Add((name, value));
        }

        var isPreview = IsPreviewRequest(request.Http);
        var privateRequired = request.User is not null || hasCookies || isPreview || statusCode >= StatusCodes.Status500InternalServerError;
        foreach (var (name, value) in parsed)
        {
            if (ShouldDropResponseHeader(name, connectionTokens)
                || (isPreview && string.Equals(name, PreviewRobotsHeader, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (TryFilterSecurityHeader(name, value, privateRequired, statusCode, out var allowed, out var filteredValue, out var isCacheControl))
            {
                if (!allowed)
                {
                    continue;
                }

                if (isCacheControl)
                {
                    setCacheControl = true;
                }

                responseHeaders[name] = filteredValue;
                continue;
            }

            if (string.Equals(name, "content-type", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "location", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "etag", StringComparison.OrdinalIgnoreCase))
            {
                responseHeaders[name] = value;
            }
            else
            {
                responseHeaders.Append(name, value);
            }
        }

        return true;
    }

    internal const string RegionHeader = "X-TerraScale-Region";

    internal static void ApplyFinalSecurityHeaders(HttpContext context, bool publicUrlIsHttps, bool authenticated, bool isPreview = false)
    {
        var response = context.Response;
        var headers = response.Headers;
        var preview = isPreview || IsPreviewRequest(context);
        EnsureRequestId(context);
        headers.Remove("Clear-Site-Data");
        headers.XContentTypeOptions = "nosniff";

        if (preview)
        {
            headers[PreviewRobotsHeader] = PreviewRobotsValue;
        }

        if (publicUrlIsHttps || context.Request.IsHttps)
        {
            headers.StrictTransportSecurity = HstsValue;
        }

        if (!headers.ContainsKey("Referrer-Policy"))
        {
            headers["Referrer-Policy"] = DefaultReferrerPolicy;
        }

        if (!headers.ContainsKey("Permissions-Policy"))
        {
            headers["Permissions-Policy"] = DefaultPermissionsPolicy;
        }

        if (!headers.ContainsKey("Cross-Origin-Opener-Policy"))
        {
            headers["Cross-Origin-Opener-Policy"] = DefaultCoop;
        }

        if (!headers.ContainsKey("Cross-Origin-Resource-Policy"))
        {
            headers["Cross-Origin-Resource-Policy"] = DefaultCorp;
        }

        if (NeedsFrameProtection(response.ContentType))
        {
            if (!headers.ContainsKey("X-Frame-Options"))
            {
                headers.XFrameOptions = DefaultFrameOptions;
            }

            if (!headers.ContainsKey("Content-Security-Policy"))
            {
                headers.ContentSecurityPolicy = DefaultFrameAncestors;
            }
        }

        if (response.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            headers.CacheControl = "no-store";
        }
        else if (preview || authenticated || headers.SetCookie.Count > 0)
        {
            headers.CacheControl = "private, no-store";
        }
    }

    internal static void ApplyErrorSecurityHeaders(HttpContext context, bool publicUrlIsHttps)
    {
        var headers = context.Response.Headers;
        EnsureRequestId(context);
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = DefaultFrameOptions;
        headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
        headers["Referrer-Policy"] = DefaultReferrerPolicy;
        headers["Permissions-Policy"] = DefaultPermissionsPolicy;
        headers["Cross-Origin-Opener-Policy"] = DefaultCoop;
        headers["Cross-Origin-Resource-Policy"] = DefaultCorp;
        if (IsPreviewRequest(context))
        {
            headers[PreviewRobotsHeader] = PreviewRobotsValue;
        }

        if (publicUrlIsHttps || context.Request.IsHttps)
        {
            headers.StrictTransportSecurity = HstsValue;
        }
    }

    private static bool ShouldDropResponseHeader(string name, HashSet<string>? connectionTokens) =>
        DroppedResponseHeaders.Contains(name)
        || name.StartsWith("x-ts-", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, RegionHeader, StringComparison.OrdinalIgnoreCase)
        || (connectionTokens is not null && connectionTokens.Contains(name));

    private static bool TryFilterSecurityHeader(
        string name,
        string value,
        bool privateRequired,
        int statusCode,
        out bool allowed,
        out string filteredValue,
        out bool isCacheControl)
    {
        isCacheControl = false;
        filteredValue = value;

        if (string.Equals(name, "x-frame-options", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = value.Trim();
            allowed = SafeFrameOptions.Contains(trimmed);
            filteredValue = trimmed.ToUpperInvariant();
            return true;
        }

        if (string.Equals(name, "referrer-policy", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = value.Trim();
            allowed = SafeReferrerPolicies.Contains(trimmed);
            filteredValue = trimmed.ToLowerInvariant();
            return true;
        }

        if (string.Equals(name, "cross-origin-opener-policy", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = value.Trim();
            allowed = SafeCoopValues.Contains(trimmed);
            filteredValue = trimmed.ToLowerInvariant();
            return true;
        }

        if (string.Equals(name, "cross-origin-resource-policy", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = value.Trim();
            allowed = SafeCorpValues.Contains(trimmed);
            filteredValue = trimmed.ToLowerInvariant();
            return true;
        }

        if (string.Equals(name, "permissions-policy", StringComparison.OrdinalIgnoreCase))
        {
            allowed = value.Length is > 0 and <= 4096;
            return true;
        }

        if (string.Equals(name, "content-security-policy", StringComparison.OrdinalIgnoreCase))
        {
            allowed = value.Length is > 0 and <= MaxHeaderValueLength;
            return true;
        }

        if (string.Equals(name, "cache-control", StringComparison.OrdinalIgnoreCase))
        {
            isCacheControl = true;
            if (statusCode >= StatusCodes.Status500InternalServerError)
            {
                allowed = true;
                filteredValue = "no-store";
                return true;
            }

            if (privateRequired)
            {
                allowed = true;
                filteredValue = "private, no-store";
                return true;
            }

            allowed = true;
            return true;
        }

        allowed = false;
        return false;
    }

    private static bool NeedsFrameProtection(string? contentType) =>
        contentType is not null
        && (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase));

    private static bool IsValidHeaderName(string name) =>
        name.Length is >= 1 and <= MaxHeaderNameLength && !name.AsSpan().ContainsAnyExcept(TokenChars);

    private static bool IsValidHeaderValue(string value)
    {
        if (value.Length > MaxHeaderValueLength)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if ((c < 0x20 && c != '\t') || c == 0x7f)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesSegment(string path, string prefix) =>
        string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase)
        || (path.Length > prefix.Length
            && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && path[prefix.Length] == '/');

    private static HashSet<string>? ParseConnectionTokens(StringValues values)
    {
        HashSet<string>? tokens = null;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is { Length: > 0 } raw)
            {
                tokens = MergeConnectionTokens(tokens, raw);
            }
        }

        return tokens;
    }

    private static HashSet<string>? MergeConnectionTokens(HashSet<string>? tokens, string raw)
    {
        var span = raw.AsSpan();
        foreach (var range in span.Split(','))
        {
            var token = span[range].Trim();
            if (!token.IsEmpty)
            {
                tokens ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                tokens.Add(token.ToString());
            }
        }

        return tokens;
    }
}
