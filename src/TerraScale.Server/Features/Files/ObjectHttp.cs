using System.Globalization;
using Microsoft.Net.Http.Headers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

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
        response.Headers.ETag = EntityTag(info).ToString();
        response.Headers.LastModified = info.UpdatedAt.ToString("R", CultureInfo.InvariantCulture);
        response.Headers[Sha256Header] = info.Sha256;
    }

    public static bool IsNotModified(HttpRequest request, ObjectInfo info)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(info);
        var values = request.Headers.IfNoneMatch;
        if (values.Count == 0)
        {
            return false;
        }

        var current = info.Sha256;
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
        request.Query.TryGetValue("disposition", out var values)
        && values.Count == 1
        && string.Equals(values[0], InlineDisposition, StringComparison.OrdinalIgnoreCase);

    private static string Opaque(string candidate)
    {
        var tag = candidate.StartsWith("W/", StringComparison.Ordinal) ? candidate[2..] : candidate;
        return tag.Length >= 2 && tag[0] == '"' && tag[^1] == '"' ? tag[1..^1] : tag;
    }
}
