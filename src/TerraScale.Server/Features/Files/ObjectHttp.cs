using System.Globalization;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public enum PreconditionEvaluation
{
    Proceed,
    NotModified,
    PreconditionFailed,
}

public static class ObjectHttp
{
    public const string Sha256Header = "X-TerraScale-Sha256";

    private const string InlineDisposition = "inline";

    public static EntityTagHeaderValue EntityTag(ObjectInfo info) => new($"\"{info.Sha256}\"");

    public static void SetSecurityHeaders(HttpResponse response, ObjectInfo info, string contentType, HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(request);
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "sandbox";
        headers[Sha256Header] = info.Sha256;
        var kind = WantsInline(request) && IsInlineSafe(contentType) ? InlineDisposition : "attachment";
        headers.ContentDisposition = $"{kind}; filename=\"{GetObjectEndpoint.SafeFileName(info.Key)}\"";
    }

    public static void SetValidators(HttpResponse response, ObjectInfo info)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(info);
        response.Headers.ETag = $"\"{info.Sha256}\"";
        response.Headers.LastModified = info.UpdatedAt.ToString("R", CultureInfo.InvariantCulture);
        response.Headers[Sha256Header] = info.Sha256;
    }

    public static PreconditionEvaluation EvaluatePreconditions(HttpRequest request, ObjectInfo info)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(info);

        var ifMatch = request.Headers.IfMatch;
        if (ifMatch.Count > 0)
        {
            if (!MatchesStrongEntityTag(ifMatch, info.Sha256))
            {
                return PreconditionEvaluation.PreconditionFailed;
            }
        }
        else if (TryParseHttpDate(request.Headers.IfUnmodifiedSince, out var unmodifiedSince)
            && TruncateSeconds(info.UpdatedAt) > unmodifiedSince)
        {
            return PreconditionEvaluation.PreconditionFailed;
        }

        var ifNoneMatch = request.Headers.IfNoneMatch;
        if (ifNoneMatch.Count > 0)
        {
            if (MatchesWeakEntityTag(ifNoneMatch, info.Sha256))
            {
                return PreconditionEvaluation.NotModified;
            }
        }
        else if (TryParseHttpDate(request.Headers.IfModifiedSince, out var modifiedSince)
            && TruncateSeconds(info.UpdatedAt) <= modifiedSince)
        {
            return PreconditionEvaluation.NotModified;
        }

        return PreconditionEvaluation.Proceed;
    }

    public static bool MatchesIfRange(HttpRequest request, ObjectInfo info)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(info);

        var values = request.Headers.IfRange;
        if (values.Count == 0)
        {
            return true;
        }

        if (values.Count > 1)
        {
            return false;
        }

        var raw = values[0]?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        if (raw.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (raw[0] == '"')
        {
            return raw.Length >= 2
                && raw[^1] == '"'
                && string.Equals(raw[1..^1], info.Sha256, StringComparison.Ordinal);
        }

        return HeaderUtilities.TryParseDate(raw, out var parsedDate)
            && TruncateSeconds(info.UpdatedAt) == TruncateSeconds(parsedDate);
    }

    public static bool IsNotModified(HttpRequest request, ObjectInfo info)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(info);
        return MatchesWeakEntityTag(request.Headers.IfNoneMatch, info.Sha256);
    }

    public static bool IsCreateOnly(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var value in request.Headers.IfNoneMatch)
        {
            if (value is not null && value.Split(',', StringSplitOptions.TrimEntries).Contains("*", StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool FailsWritePrecondition(HttpRequest request, ObjectInfo? existing)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ifMatch = request.Headers.IfMatch;
        if (ifMatch.Count > 0)
        {
            return existing is null || !MatchesStrongEntityTag(ifMatch, existing.Sha256);
        }

        if (existing is not null
            && TryParseHttpDate(request.Headers.IfUnmodifiedSince, out var unmodifiedSince)
            && TruncateSeconds(existing.UpdatedAt) > unmodifiedSince)
        {
            return true;
        }

        return false;
    }

    public static bool IsInlineSafe(string contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var parsed))
        {
            return false;
        }

        var type = parsed.Type.Value?.ToLowerInvariant() ?? string.Empty;
        var subType = parsed.SubType.Value?.ToLowerInvariant() ?? string.Empty;
        if (subType.Contains("svg", StringComparison.Ordinal)
            || subType.Contains("html", StringComparison.Ordinal)
            || subType.Contains("xml", StringComparison.Ordinal)
            || subType.Contains("javascript", StringComparison.Ordinal))
        {
            return false;
        }

        return (type == "image" && subType is "png" or "jpeg" or "webp" or "gif")
            || (type == "application" && subType == "pdf")
            || type is "video" or "audio";
    }

    private static bool WantsInline(HttpRequest request) =>
        request.QueryString.HasValue
        && request.Query.TryGetValue("disposition", out var values)
        && values.Count == 1
        && string.Equals(values[0], InlineDisposition, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesStrongEntityTag(StringValues values, string current)
    {
        foreach (var value in values)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var candidate in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (candidate == "*")
                {
                    return true;
                }

                if (candidate.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (candidate.Length >= 2
                    && candidate[0] == '"'
                    && candidate[^1] == '"'
                    && string.Equals(candidate[1..^1], current, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesWeakEntityTag(StringValues values, string current)
    {
        if (values.Count == 0)
        {
            return false;
        }

        foreach (var value in values)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var candidate in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (candidate == "*" || string.Equals(Opaque(candidate), current, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParseHttpDate(StringValues values, out DateTimeOffset result)
    {
        result = default;
        if (values.Count != 1)
        {
            return false;
        }

        var raw = values[0];
        if (string.IsNullOrWhiteSpace(raw) || !HeaderUtilities.TryParseDate(raw.Trim(), out var parsed))
        {
            return false;
        }

        result = TruncateSeconds(parsed);
        return true;
    }

    private static DateTimeOffset TruncateSeconds(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    private static string Opaque(string candidate)
    {
        var tag = candidate.StartsWith("W/", StringComparison.Ordinal) ? candidate[2..] : candidate;
        return tag.Length >= 2 && tag[0] == '"' && tag[^1] == '"' ? tag[1..^1] : tag;
    }
}
