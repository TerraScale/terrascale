using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Infrastructure;

public static class ReadCacheHeaders
{
    public const string CloudflareCdnCacheControlHeader = "Cloudflare-CDN-Cache-Control";
    public const string CacheTagHeader = "Cache-Tag";
    public const string BookmarkHeader = "X-TerraScale-Bookmark";
    public const string EdgeAuthHeader = "X-TS-Edge-Auth";
    public const string ReadTokenHeader = "X-TerraScale-Read-Token";

    public const string CacheControlPublicRevalidate = "public, max-age=0, must-revalidate";
    public const string CacheControlNoStore = "no-store";
    internal const string PrivateReadPolicy = "private, max-age=30, must-revalidate";

    private const int MaxTagSegmentLength = 256;
    private const int TruncatedTagPrefixLength = 64;
    private const int EtagDigestBytes = 16;

    private static readonly SearchValues<char> SafeTagChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.");

    private static readonly SearchValues<char> DisallowedEtagChars =
        SearchValues.Create("\"\r\n");

    public static string DatabaseTag(string projectId, string database) =>
        $"db:{SanitizeTagSegment(projectId)}:{SanitizeTagSegment(database)}";

    public static string CollectionTag(string projectId, string database, string collection) =>
        $"col:{SanitizeTagSegment(projectId)}:{SanitizeTagSegment(database)}:{SanitizeTagSegment(collection)}";

    public static string AllDocumentsTag(string projectId, string database, string collection) =>
        $"docs:{SanitizeTagSegment(projectId)}:{SanitizeTagSegment(database)}:{SanitizeTagSegment(collection)}";

    public static string DocumentTag(string projectId, string database, string collection, string id) =>
        $"doc:{SanitizeTagSegment(projectId)}:{SanitizeTagSegment(database)}:{SanitizeTagSegment(collection)}:{SanitizeTagSegment(id)}";

    private static readonly string CachedExposedHeaders = string.Join(", ", HttpHardeningMiddleware.ExposedHeaders);

    public static void ApplyCacheableRead(
        HttpResponse response,
        int ttlSeconds,
        int swrSeconds,
        string etag,
        ReadOnlySpan<string> tags)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentOutOfRangeException.ThrowIfLessThan(ttlSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(swrSeconds);
        ArgumentException.ThrowIfNullOrEmpty(etag);

        ApplyPreformattedCacheableRead(
            response,
            FormatCdnCacheControl(ttlSeconds, swrSeconds),
            FormatEtag(etag),
            JoinTags(tags));
    }

    internal static void ApplyPreformattedCacheableRead(
        HttpResponse response,
        string cdnCacheControl,
        string formattedEtag,
        string joinedTags)
    {
        response.Headers.CacheControl = CacheControlPublicRevalidate;
        response.Headers[CloudflareCdnCacheControlHeader] = cdnCacheControl;
        response.Headers.ETag = formattedEtag;
        if (joinedTags.Length > 0)
        {
            response.Headers[CacheTagHeader] = joinedTags;
        }
        else
        {
            response.Headers.Remove(CacheTagHeader);
        }

        NormalizeCachedCorsHeaders(response);
    }

    internal static void NormalizeCachedCorsHeaders(HttpResponse response)
    {
        var headers = response.Headers;
        headers.AccessControlAllowOrigin = "*";
        headers.Remove("Access-Control-Allow-Credentials");
        headers.AccessControlExposeHeaders = CachedExposedHeaders;
        headers.Remove("Vary");
    }

    internal static string FormatCdnCacheControl(int ttlSeconds, int swrSeconds)
    {
        var cached = Volatile.Read(ref s_cachedCdnControl);
        if (cached is not null && cached.TtlSeconds == ttlSeconds && cached.SwrSeconds == swrSeconds)
        {
            return cached.Value;
        }

        var formatted = $"max-age={ttlSeconds.ToString(CultureInfo.InvariantCulture)}, stale-while-revalidate={swrSeconds.ToString(CultureInfo.InvariantCulture)}";
        Volatile.Write(ref s_cachedCdnControl, new CachedCdnControl(ttlSeconds, swrSeconds, formatted));
        return formatted;
    }

    private sealed record CachedCdnControl(int TtlSeconds, int SwrSeconds, string Value);

    private static CachedCdnControl? s_cachedCdnControl;

    internal static void AllowPrivateCache(HttpContext context)
    {
        var headers = context.Request.Headers;
        if (headers["X-TerraScale-Read-Cache"] == "private"
            && !headers.ContainsKey(BookmarkHeader)
            && !headers.ContainsKey("Cookie")
            && headers.Authorization.Count == 1
            && !context.Response.Headers.ContainsKey("Set-Cookie")
            && !context.Response.Headers.ContainsKey(ReadTokenHeader))
        {
            context.Response.Headers.CacheControl = PrivateReadPolicy;
        }
    }

    public static void ApplyNoStore(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.HasStarted)
        {
            return;
        }

        response.Headers.CacheControl = CacheControlNoStore;
        response.Headers.Remove(CloudflareCdnCacheControlHeader);
        response.Headers.Remove(CacheTagHeader);
    }

    public static string ComputeWeakEtag(ReadOnlySpan<byte> payload)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, digest);
        Span<char> tag = stackalloc char[4 + 2 * EtagDigestBytes];
        "W/\"".CopyTo(tag);
        Convert.TryToHexStringLower(digest[..EtagDigestBytes], tag[3..^1], out _);
        tag[^1] = '"';
        return new string(tag);
    }

    public static bool MatchesIfNoneMatch(HttpRequest request, string etag)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(etag))
        {
            return false;
        }

        var headerValues = request.Headers.IfNoneMatch;
        if (headerValues.Count == 0)
        {
            return false;
        }

        var targetTag = ExtractOpaqueEtag(FormatEtag(etag).AsSpan());
        for (var i = 0; i < headerValues.Count; i++)
        {
            var raw = headerValues[i];
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            foreach (var range in raw.AsSpan().Split(','))
            {
                var candidate = raw.AsSpan(range).Trim();
                if (candidate.SequenceEqual("*"))
                {
                    return true;
                }

                if (ExtractOpaqueEtag(candidate) is { IsEmpty: false } candidateTag
                    && candidateTag.SequenceEqual(targetTag))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static string SanitizeTagSegment(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        if (value.Length <= MaxTagSegmentLength && value.AsSpan().IndexOfAnyExcept(SafeTagChars) < 0)
        {
            return value;
        }

        var utf8 = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(Math.Min(utf8.Length * 3, MaxTagSegmentLength + 16));
        foreach (var b in utf8)
        {
            if (IsSafeTagByte(b))
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%');
                builder.Append(HexUpper(b >> 4));
                builder.Append(HexUpper(b & 0x0F));
            }
        }

        if (builder.Length <= MaxTagSegmentLength)
        {
            return builder.ToString();
        }

        var prefixLength = TruncatedTagPrefixLength;
        if (builder[prefixLength - 1] == '%')
        {
            prefixLength -= 1;
        }
        else if (prefixLength >= 2 && builder[prefixLength - 2] == '%')
        {
            prefixLength -= 2;
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(utf8, digest);
        return $"{builder.ToString(0, prefixLength)}~{Convert.ToHexStringLower(digest[..EtagDigestBytes])}";
    }

    internal static string FormatEtag(string etag)
    {
        var span = etag.AsSpan().Trim();
        if (span.Length >= 4
            && span.StartsWith("W/\"", StringComparison.Ordinal)
            && span[^1] == '"'
            && span[3..^1].IndexOfAny(DisallowedEtagChars) < 0)
        {
            return span.Length == etag.Length ? etag : span.ToString();
        }

        if (span.Length >= 2
            && span[0] == '"'
            && span[^1] == '"'
            && span[1..^1].IndexOfAny(DisallowedEtagChars) < 0)
        {
            return span.Length == etag.Length ? etag : span.ToString();
        }

        if (span.IndexOfAny(DisallowedEtagChars) >= 0)
        {
            throw new ArgumentException("ETag value contains invalid characters.", nameof(etag));
        }

        return $"\"{span}\"";
    }

    private static ReadOnlySpan<char> ExtractOpaqueEtag(ReadOnlySpan<char> candidate)
    {
        var trimmed = candidate.Trim();
        if (trimmed.StartsWith("W/", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"'
            ? trimmed[1..^1]
            : [];
    }

    internal static string JoinTags(ReadOnlySpan<string> tags)
    {
        if (tags.IsEmpty)
        {
            return string.Empty;
        }

        if (tags.Length == 1)
        {
            return tags[0] ?? string.Empty;
        }

        foreach (var tag in tags)
        {
            if (string.IsNullOrEmpty(tag))
            {
                return JoinNonEmptyTags(tags);
            }
        }

        return string.Join(',', tags);
    }

    private static string JoinNonEmptyTags(ReadOnlySpan<string> tags)
    {
        var builder = new StringBuilder();
        foreach (var tag in tags)
        {
            if (string.IsNullOrEmpty(tag))
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(tag);
        }

        return builder.ToString();
    }

    private static bool IsSafeTagByte(byte b) =>
        (b >= 'A' && b <= 'Z')
        || (b >= 'a' && b <= 'z')
        || (b >= '0' && b <= '9')
        || b is (byte)'-' or (byte)'_' or (byte)'.';

    private static char HexUpper(int nibble) =>
        (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
}
