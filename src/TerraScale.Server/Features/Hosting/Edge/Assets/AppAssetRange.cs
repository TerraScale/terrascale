using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Assets;

internal readonly record struct AssetByteRange(long Start, long End)
{
    public long Length => End - Start + 1;
}

internal enum AssetRangeResult
{
    None,
    Satisfiable,
    Unsatisfiable,
}

internal static class AppAssetRange
{
    public static bool HasTraversalOrForbiddenEscape(HttpContext http, string relative)
    {
        if (!AppReleaseDigest.IsValidAssetPath(relative))
        {
            return true;
        }

        var rawTarget = http.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(rawTarget))
        {
            return false;
        }

        var path = rawTarget.AsSpan();
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var schemeEnd = path.IndexOf("://");
            if (schemeEnd >= 0)
            {
                var afterScheme = path[(schemeEnd + 3)..];
                var slash = afterScheme.IndexOf('/');
                path = slash >= 0 ? afterScheme[slash..] : ReadOnlySpan<char>.Empty;
            }
        }

        var cut = path.IndexOfAny('?', '#');
        if (cut >= 0)
        {
            path = path[..cut];
        }

        if (path.Contains('\\')
            || path.Contains('\0')
            || path.Contains("..", StringComparison.Ordinal)
            || path.Contains("/./", StringComparison.Ordinal)
            || path.EndsWith("/.", StringComparison.Ordinal))
        {
            return true;
        }

        if (path.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%00", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool MatchesIfNoneMatch(StringValues values, string strongSha256)
    {
        if (values.Count == 0)
        {
            return false;
        }

        var current = new EntityTagHeaderValue($"\"{strongSha256}\"");
        for (var i = 0; i < values.Count; i++)
        {
            var raw = values[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (string.Equals(raw.Trim(), "*", StringComparison.Ordinal))
            {
                return true;
            }

            if (!EntityTagHeaderValue.TryParseList([raw], out var candidates))
            {
                continue;
            }

            for (var j = 0; j < candidates.Count; j++)
            {
                var candidate = candidates[j];
                if (candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(current, useStrongComparison: false))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool MatchesIfRange(StringValues values, string strongSha256)
    {
        if (values.Count == 0)
        {
            return true;
        }

        if (values.Count > 1)
        {
            return false;
        }

        var raw = values[0]?.Trim();
        if (string.IsNullOrEmpty(raw) || raw.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!EntityTagHeaderValue.TryParse(raw, out var candidate))
        {
            return false;
        }

        var current = new EntityTagHeaderValue($"\"{strongSha256}\"");
        return candidate.Compare(current, useStrongComparison: true);
    }

    public static AssetRangeResult ParseSingleRange(StringValues values, long totalLength, out AssetByteRange range)
    {
        range = default;
        if (values.Count != 1)
        {
            return AssetRangeResult.None;
        }

        var span = values[0].AsSpan().Trim();
        if (span.IsEmpty || !span.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return AssetRangeResult.None;
        }

        var spec = span[6..].Trim();
        if (spec.IsEmpty || spec.Contains(','))
        {
            return AssetRangeResult.None;
        }

        var dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return AssetRangeResult.None;
        }

        var startSpan = spec[..dash].Trim();
        var endSpan = spec[(dash + 1)..].Trim();
        if (startSpan.IsEmpty && endSpan.IsEmpty)
        {
            return AssetRangeResult.None;
        }

        if (startSpan.IsEmpty)
        {
            if (!long.TryParse(endSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix))
            {
                return AssetRangeResult.None;
            }

            if (suffix <= 0 || totalLength <= 0)
            {
                return AssetRangeResult.Unsatisfiable;
            }

            var start = suffix >= totalLength ? 0L : totalLength - suffix;
            range = new AssetByteRange(start, totalLength - 1);
            return AssetRangeResult.Satisfiable;
        }

        if (!long.TryParse(startSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedStart))
        {
            return AssetRangeResult.None;
        }

        if (endSpan.IsEmpty)
        {
            if (totalLength <= 0 || parsedStart >= totalLength)
            {
                return AssetRangeResult.Unsatisfiable;
            }

            range = new AssetByteRange(parsedStart, totalLength - 1);
            return AssetRangeResult.Satisfiable;
        }

        if (!long.TryParse(endSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedEnd))
        {
            return AssetRangeResult.None;
        }

        if (parsedStart > parsedEnd || totalLength <= 0 || parsedStart >= totalLength)
        {
            return AssetRangeResult.Unsatisfiable;
        }

        range = new AssetByteRange(parsedStart, Math.Min(parsedEnd, totalLength - 1));
        return AssetRangeResult.Satisfiable;
    }
}
