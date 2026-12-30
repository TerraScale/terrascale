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

public readonly record struct ObjectWriteConditions(
    StringValues IfMatch,
    StringValues IfNoneMatch,
    DateTimeOffset? IfUnmodifiedSince)
{
    public bool HasConditions => IfMatch.Count > 0 || IfNoneMatch.Count > 0 || IfUnmodifiedSince.HasValue;
}

public static class ObjectHttp
{
    public const string Sha256Header = "X-TerraScale-Sha256";

    private const string InlineDisposition = "inline";

    public static EntityTagHeaderValue EntityTag(ObjectInfo info) => new($"\"{info.Sha256}\"");

    public static void SetSecurityHeaders(HttpResponse response, ObjectInfo info, string contentType, HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        SetSecurityHeaders(response, info, contentType, WantsInline(request));
    }

    public static void SetSecurityHeaders(HttpResponse response, ObjectInfo info, string contentType, bool allowInline)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(contentType);
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        var html = contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
        headers.ContentSecurityPolicy = "sandbox; frame-ancestors 'none'";
        if (html)
        {
            headers.XFrameOptions = "DENY";
        }

        headers[Sha256Header] = info.Sha256;
        var kind = allowInline && IsInlineSafe(contentType) ? InlineDisposition : "attachment";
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
            if (!MatchesEntityTag(ifMatch, info.Sha256, strong: true))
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
            if (MatchesEntityTag(ifNoneMatch, info.Sha256, strong: false))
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
        return MatchesEntityTag(request.Headers.IfNoneMatch, info.Sha256, strong: false);
    }

    public static ObjectWriteConditions WriteConditions(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var headers = request.Headers;
        return new ObjectWriteConditions(
            headers.IfMatch,
            headers.IfNoneMatch,
            TryParseHttpDate(headers.IfUnmodifiedSince, out var date) ? date : null);
    }

    public static bool FailsWritePrecondition(ObjectWriteConditions conditions, string? sha256, DateTimeOffset updatedAt)
    {
        if (sha256 is null)
        {
            return conditions.IfMatch.Count > 0;
        }

        if (conditions.IfMatch.Count > 0)
        {
            if (!MatchesEntityTag(conditions.IfMatch, sha256, strong: true))
            {
                return true;
            }
        }
        else if (conditions.IfUnmodifiedSince is { } unmodifiedSince && TruncateSeconds(updatedAt) > unmodifiedSince)
        {
            return true;
        }

        return MatchesEntityTag(conditions.IfNoneMatch, sha256, strong: false);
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

    private static bool MatchesEntityTag(StringValues values, string current, bool strong)
    {
        if (values.Count == 0)
        {
            return false;
        }

        var raw = values.ToString();
        if (!strong && string.Equals(raw, current, StringComparison.Ordinal))
        {
            return true;
        }

        if (!EntityTagHeaderValue.TryParseStrictList([raw], out var candidates))
        {
            return false;
        }

        var tag = new EntityTagHeaderValue($"\"{current}\"");
        foreach (var candidate in candidates)
        {
            if (candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(tag, strong))
            {
                return true;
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
}
