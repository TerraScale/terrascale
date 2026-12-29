using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

internal sealed record AppCachePreparedEntry(
    int Status,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    byte[] Body,
    string ETag,
    string? ContentType,
    string? ContentEncoding,
    AppCacheVaryFlags VaryFlags,
    TimeSpan SMaxAge,
    TimeSpan StaleWhileRevalidate,
    IReadOnlyList<string> Tags);

internal readonly record struct AppCacheBypass(string Reason);
internal readonly record struct AppCacheCacheable(AppCachePreparedEntry Entry);
internal readonly union AppCacheHeaderDecision(AppCacheCacheable, AppCacheBypass);

internal static class AppCacheRules
{
    public const string CacheStatusHeader = "X-TS-Cache";
    public const string CacheTagsHeader = "X-TS-Cache-Tags";
    public const string TenantSessionHeader = "X-TS-Tenant-Session";
    public const string LegacyTenantSessionHeader = "X-Tenant-Session";
    public const string SessionHeader = "X-TS-Session";

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection",
        "keep-alive",
        "proxy-authenticate",
        "proxy-authorization",
        "te",
        "trailers",
        "transfer-encoding",
        "upgrade",
        "content-length",
        "set-cookie",
        "host",
    };

    public static bool IsCacheableStatus(int status) => status is 200 or 301 or 404 or 410;

    public static string? CheckRequest(AppEdgeRequest request)
    {
        var method = request.Http.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            return "method";
        }

        if (request.User is not null)
        {
            return "signed_in_user";
        }

        if (AppEdgeHeaders.IsPreviewRequest(request.Http))
        {
            return "preview";
        }

        var headers = request.Http.Request.Headers;
        if (HasNonEmptyHeader(headers.Authorization) || HasNonEmptyHeader(headers.ProxyAuthorization))
        {
            return "authorization";
        }

        if (HasNonEmptyHeader(headers[TenantSessionHeader]) || HasNonEmptyHeader(headers[LegacyTenantSessionHeader]))
        {
            return "tenant_session";
        }

        if (HasNonEmptyHeader(headers[SessionHeader]))
        {
            return "signed_in_user";
        }

        if (HasNonEmptyHeader(headers.Range))
        {
            return "range_request";
        }

        if (HasSessionOrTenantCookie(request.Http.Request.Cookies, headers.Cookie, out var cookieReason))
        {
            return cookieReason;
        }

        return null;
    }

    public static AppCacheHeaderDecision EvaluateResponse(AppCallOutput output, AppCacheOptions options)
    {
        var meta = output.Meta;
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return new AppCacheBypass("invalid_meta");
        }

        if (!meta.TryGetProperty("status", out var statusElement)
            || statusElement.ValueKind != JsonValueKind.Number
            || !statusElement.TryGetInt32(out var status)
            || !IsCacheableStatus(status))
        {
            return new AppCacheBypass("status");
        }

        if (meta.TryGetProperty("directive", out var directive) && directive.ValueKind != JsonValueKind.Null && directive.ValueKind != JsonValueKind.Undefined)
        {
            return new AppCacheBypass("directive");
        }

        if (meta.TryGetProperty("cookies", out var cookies) && cookies.ValueKind == JsonValueKind.Array && cookies.GetArrayLength() > 0)
        {
            return new AppCacheBypass("set_cookie");
        }

        var rawHeaders = new List<KeyValuePair<string, string>>();
        if (meta.TryGetProperty("headers", out var headersElement) && headersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var pair in headersElement.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2)
                {
                    continue;
                }

                var name = pair[0].GetString();
                var value = pair[1].GetString();
                if (string.IsNullOrWhiteSpace(name) || value is null)
                {
                    continue;
                }

                rawHeaders.Add(new KeyValuePair<string, string>(name.Trim(), value));
            }
        }

        var cacheControlValues = new List<string>();
        var varyValues = new List<string>();
        var tagValues = new List<string>();
        string? existingETag = null;
        string? contentType = null;
        string? contentEncoding = null;
        var filteredHeaders = new List<KeyValuePair<string, string>>(rawHeaders.Count);
        var estimatedHeaderBytes = 0;

        for (var i = 0; i < rawHeaders.Count; i++)
        {
            var name = rawHeaders[i].Key;
            var value = rawHeaders[i].Value;

            if (string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                return new AppCacheBypass("set_cookie");
            }

            if (string.Equals(name, "Cache-Control", StringComparison.OrdinalIgnoreCase))
            {
                cacheControlValues.Add(value);
                filteredHeaders.Add(new KeyValuePair<string, string>("Cache-Control", value));
                estimatedHeaderBytes += name.Length + value.Length;
                continue;
            }

            if (string.Equals(name, "Vary", StringComparison.OrdinalIgnoreCase))
            {
                varyValues.Add(value);
                filteredHeaders.Add(new KeyValuePair<string, string>("Vary", value));
                estimatedHeaderBytes += name.Length + value.Length;
                continue;
            }

            if (string.Equals(name, CacheTagsHeader, StringComparison.OrdinalIgnoreCase))
            {
                tagValues.Add(value);
                continue;
            }

            if (name.StartsWith("x-ts-", StringComparison.OrdinalIgnoreCase) || HopByHopHeaders.Contains(name))
            {
                continue;
            }

            if (string.Equals(name, "ETag", StringComparison.OrdinalIgnoreCase))
            {
                existingETag = value.Trim();
                continue;
            }

            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentType = value;
            }
            else if (string.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                contentEncoding = value;
            }

            filteredHeaders.Add(new KeyValuePair<string, string>(name, value));
            estimatedHeaderBytes += name.Length + value.Length;
        }

        if (cacheControlValues.Count == 0)
        {
            return new AppCacheBypass("missing_cache_control");
        }

        var ccResult = ParseCacheControl(cacheControlValues, options, out var sMaxAge, out var swr);
        if (ccResult is not null)
        {
            return new AppCacheBypass(ccResult);
        }

        var varyResult = ParseVary(varyValues, out var varyFlags);
        if (varyResult is not null)
        {
            return new AppCacheBypass(varyResult);
        }

        if (!TryParseTags(tagValues, options, out var tags))
        {
            return new AppCacheBypass("invalid_tags");
        }

        if (output.Body.Length > options.MaxEntryBytes || (long)output.Body.Length + estimatedHeaderBytes * 2L > options.MaxEntryBytes)
        {
            return new AppCacheBypass("too_large");
        }

        var bodyBytes = output.Body.IsEmpty ? [] : output.Body.ToArray();
        var etag = IsValidETag(existingETag)
            ? existingETag!
            : AppCacheKeyBuilder.ComputeETag(status, contentType, contentEncoding, bodyBytes);

        return new AppCacheCacheable(new AppCachePreparedEntry(
            status,
            filteredHeaders,
            bodyBytes,
            etag,
            contentType,
            contentEncoding,
            varyFlags,
            sMaxAge,
            swr,
            tags));
    }

    public static bool MatchesIfNoneMatch(StringValues ifNoneMatch, string etag)
    {
        if (ifNoneMatch.Count == 0 || string.IsNullOrEmpty(etag))
        {
            return false;
        }

        var target = StripWeakPrefix(etag.AsSpan().Trim());
        for (var i = 0; i < ifNoneMatch.Count; i++)
        {
            var header = ifNoneMatch[i];
            if (string.IsNullOrWhiteSpace(header))
            {
                continue;
            }

            var span = header.AsSpan();
            var start = 0;
            var inQuotes = false;
            for (var j = 0; j <= span.Length; j++)
            {
                var atEnd = j == span.Length;
                if (!atEnd && span[j] == '"' && (j == 0 || span[j - 1] != '\\'))
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (!atEnd && (span[j] != ',' || inQuotes))
                {
                    continue;
                }

                var candidate = span[start..j].Trim();
                start = j + 1;
                if (candidate.IsEmpty)
                {
                    continue;
                }

                if (candidate is "*")
                {
                    return true;
                }

                if (StripWeakPrefix(candidate).SequenceEqual(target))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsValidETag(string? etag)
    {
        if (string.IsNullOrWhiteSpace(etag))
        {
            return false;
        }

        var span = etag.AsSpan().Trim();
        if (span.StartsWith("W/", StringComparison.Ordinal))
        {
            span = span[2..];
        }

        return span.Length >= 2 && span[0] == '"' && span[^1] == '"' && !span[1..^1].ContainsAny('\r', '\n');
    }

    private static ReadOnlySpan<char> StripWeakPrefix(ReadOnlySpan<char> tag) =>
        tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..].Trim() : tag;

    private static string? ParseCacheControl(
        List<string> headers,
        AppCacheOptions options,
        out TimeSpan sMaxAge,
        out TimeSpan swr)
    {
        sMaxAge = TimeSpan.Zero;
        swr = TimeSpan.Zero;
        var hasPublic = false;
        var hasSMaxAge = false;
        long sMaxAgeSeconds = 0;
        long swrSeconds = 0;

        for (var i = 0; i < headers.Count; i++)
        {
            var span = headers[i].AsSpan();
            var start = 0;
            var inQuotes = false;
            for (var j = 0; j <= span.Length; j++)
            {
                var atEnd = j == span.Length;
                if (!atEnd && span[j] == '"' && (j == 0 || span[j - 1] != '\\'))
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (!atEnd && (span[j] != ',' || inQuotes))
                {
                    continue;
                }

                var directive = span[start..j].Trim();
                start = j + 1;
                if (directive.IsEmpty)
                {
                    continue;
                }

                var eq = directive.IndexOf('=');
                var name = (eq >= 0 ? directive[..eq] : directive).Trim();
                var rawValue = eq >= 0 ? directive[(eq + 1)..].Trim() : ReadOnlySpan<char>.Empty;

                if (name.Equals("private", StringComparison.OrdinalIgnoreCase))
                {
                    return "private";
                }

                if (name.Equals("no-store", StringComparison.OrdinalIgnoreCase))
                {
                    return "no_store";
                }

                if (name.Equals("no-cache", StringComparison.OrdinalIgnoreCase))
                {
                    return "no_cache";
                }

                if (name.Equals("public", StringComparison.OrdinalIgnoreCase))
                {
                    if (eq >= 0)
                    {
                        return "invalid_cache_control";
                    }

                    hasPublic = true;
                }
                else if (name.Equals("s-maxage", StringComparison.OrdinalIgnoreCase))
                {
                    if (eq < 0 || !TryParseNonNegativeSeconds(rawValue, out var parsed))
                    {
                        return "invalid_cache_control";
                    }

                    if (parsed <= 0)
                    {
                        return "non_positive_s_maxage";
                    }

                    if (hasSMaxAge && sMaxAgeSeconds != parsed)
                    {
                        sMaxAgeSeconds = Math.Min(sMaxAgeSeconds, parsed);
                    }
                    else
                    {
                        sMaxAgeSeconds = parsed;
                        hasSMaxAge = true;
                    }
                }
                else if (name.Equals("stale-while-revalidate", StringComparison.OrdinalIgnoreCase))
                {
                    if (eq < 0 || !TryParseNonNegativeSeconds(rawValue, out var parsed))
                    {
                        return "invalid_cache_control";
                    }

                    swrSeconds = parsed;
                }
            }
        }

        if (!hasPublic)
        {
            return "not_public";
        }

        if (!hasSMaxAge)
        {
            return "missing_s_maxage";
        }

        var maxSMaxAgeSeconds = (long)Math.Max(1, options.MaxSMaxAge.TotalSeconds);
        var maxSwrSeconds = (long)Math.Max(0, options.MaxStaleWhileRevalidate.TotalSeconds);
        sMaxAge = TimeSpan.FromSeconds(Math.Min(sMaxAgeSeconds, maxSMaxAgeSeconds));
        swr = TimeSpan.FromSeconds(Math.Min(swrSeconds, maxSwrSeconds));
        return null;
    }

    private static bool TryParseNonNegativeSeconds(ReadOnlySpan<char> value, out long seconds)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1];
        }

        if (value.IsEmpty)
        {
            seconds = 0;
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
            {
                seconds = 0;
                return false;
            }
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds >= 0;
    }

    private static string? ParseVary(List<string> headers, out AppCacheVaryFlags flags)
    {
        flags = AppCacheVaryFlags.None;
        for (var i = 0; i < headers.Count; i++)
        {
            var span = headers[i].AsSpan();
            var start = 0;
            while (start <= span.Length)
            {
                var comma = span[start..].IndexOf(',');
                var token = (comma >= 0 ? span.Slice(start, comma) : span[start..]).Trim();
                start = comma >= 0 ? start + comma + 1 : span.Length + 1;
                if (token.IsEmpty)
                {
                    continue;
                }

                if (token.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    flags |= AppCacheVaryFlags.AcceptEncoding;
                }
                else if (token.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase))
                {
                    flags |= AppCacheVaryFlags.AcceptLanguage;
                }
                else
                {
                    return "vary";
                }
            }
        }

        return null;
    }

    private static bool TryParseTags(List<string> headerValues, AppCacheOptions options, out IReadOnlyList<string> tags)
    {
        if (headerValues.Count == 0)
        {
            tags = [];
            return true;
        }

        var unique = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        for (var i = 0; i < headerValues.Count; i++)
        {
            var span = headerValues[i].AsSpan();
            var start = 0;
            while (start <= span.Length)
            {
                var comma = span[start..].IndexOf(',');
                var raw = (comma >= 0 ? span.Slice(start, comma) : span[start..]).Trim();
                start = comma >= 0 ? start + comma + 1 : span.Length + 1;
                if (raw.IsEmpty)
                {
                    continue;
                }

                var tag = new string(raw);
                if (!AppCacheValidation.IsValidTag(tag, options.MaxTagLength))
                {
                    tags = [];
                    return false;
                }

                if (unique.Add(tag))
                {
                    if (ordered.Count >= options.MaxTagsPerEntry)
                    {
                        tags = [];
                        return false;
                    }

                    ordered.Add(tag);
                }
            }
        }

        tags = ordered;
        return true;
    }

    private static bool HasNonEmptyHeader(StringValues values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(values[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSessionOrTenantCookie(IRequestCookieCollection cookies, StringValues rawCookieHeaders, out string reason)
    {
        foreach (var pair in cookies)
        {
            if (IsBlockedCookieName(pair.Key, out reason))
            {
                return true;
            }
        }

        for (var i = 0; i < rawCookieHeaders.Count; i++)
        {
            var header = rawCookieHeaders[i];
            if (string.IsNullOrEmpty(header))
            {
                continue;
            }

            var span = header.AsSpan();
            var start = 0;
            while (start < span.Length)
            {
                var semi = span[start..].IndexOf(';');
                var part = (semi >= 0 ? span.Slice(start, semi) : span[start..]).Trim();
                start = semi >= 0 ? start + semi + 1 : span.Length;
                if (part.IsEmpty)
                {
                    continue;
                }

                var eq = part.IndexOf('=');
                var name = (eq >= 0 ? part[..eq] : part).Trim();
                if (IsBlockedCookieName(name, out reason))
                {
                    return true;
                }
            }
        }

        reason = string.Empty;
        return false;
    }

    private static bool IsBlockedCookieName(ReadOnlySpan<char> name, out string reason)
    {
        if (name.Equals("ts_session", StringComparison.OrdinalIgnoreCase)
            || name.Equals("__Host-ts-session", StringComparison.OrdinalIgnoreCase)
            || name.Equals(AppEdgeHeaders.HttpsSessionCookie, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(AppEdgeHeaders.HttpsSessionCookie + "-", StringComparison.OrdinalIgnoreCase)
            || name.Equals(AppEdgeHeaders.LocalSessionCookie, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(AppEdgeHeaders.LocalSessionCookie + "-", StringComparison.OrdinalIgnoreCase)
            || name.Equals(AppEdgeHeaders.SecureSessionCookie, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(AppEdgeHeaders.SecureSessionCookie + "-", StringComparison.OrdinalIgnoreCase))
        {
            reason = "session_cookie";
            return true;
        }

        if (name.Equals("__Host-ts-tenant", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("__Host-ts-tenant-", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ts-local-tenant", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ts-local-tenant-", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ts_tenant", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ts_tenant_", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ts-tenant", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ts-tenant-", StringComparison.OrdinalIgnoreCase))
        {
            reason = "tenant_session";
            return true;
        }

        reason = string.Empty;
        return false;
    }
}
