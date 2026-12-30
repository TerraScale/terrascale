using System.Buffers;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Outbound;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal sealed record ParsedProxyDirective(
    string Url,
    string Method,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    IReadOnlyList<KeyValuePair<string, string>> SecretHeaders,
    string? Transform,
    TimeSpan IdleTimeout,
    ReadOnlyMemory<byte> Body);

internal readonly union ProxyDirectiveParseResult(ParsedProxyDirective, HostFailure);

internal static class ProxyDirectiveParser
{
    private const int MaxHeaders = 64;
    private const int MaxHeaderNameBytes = 128;
    private const int MaxHeaderValueBytes = 8 * 1024;
    private const int MaxTotalHeaderBytes = 64 * 1024;
    private const int MaxExportNameLength = 64;

    private static readonly SearchValues<char> ExportTailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly HashSet<string> AllowedMethods = new(StringComparer.Ordinal)
    {
        "GET",
        "HEAD",
        "POST",
        "PUT",
        "PATCH",
        "DELETE",
        "OPTIONS",
    };

    public static ProxyDirectiveParseResult Parse(
        JsonElement directive,
        ReadOnlyMemory<byte> body,
        AppProxyOptions options)
    {
        if (directive.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("The proxy directive must be an object.");
        }

        if (body.Length > options.MaxRequestBodyBytes)
        {
            return HostFailure.Limit($"The proxy request body exceeds {options.MaxRequestBodyBytes} bytes.");
        }

        if (!directive.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
        {
            return HostFailure.Invalid("The proxy url field is required.");
        }

        var url = urlEl.GetString();
        if (string.IsNullOrWhiteSpace(url) || url.Length > OutboundGuard.MaxUrlLength)
        {
            return HostFailure.Invalid($"The proxy url must be between 1 and {OutboundGuard.MaxUrlLength} characters.");
        }

        var method = body.IsEmpty ? "GET" : "POST";
        if (directive.TryGetProperty("method", out var methodEl) && methodEl.ValueKind != JsonValueKind.Null)
        {
            if (methodEl.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid("The proxy method field must be a string.");
            }

            var rawMethod = methodEl.GetString();
            if (string.IsNullOrEmpty(rawMethod) || rawMethod.Length > 16)
            {
                return HostFailure.Invalid("The proxy HTTP method is invalid.");
            }

            var normalized = rawMethod.ToUpperInvariant();
            if (!AllowedMethods.Contains(normalized))
            {
                return HostFailure.Invalid("The proxy HTTP method is not allowed.");
            }

            method = normalized;
        }

        var headerCount = 0;
        var headerBytes = 0;
        List<KeyValuePair<string, string>> headers = [];
        if (directive.TryGetProperty("headers", out var headersEl) && headersEl.ValueKind != JsonValueKind.Null)
        {
            if (ParseHeaders(headersEl, "headers", headers, ref headerCount, ref headerBytes) is { } failure)
            {
                return failure;
            }
        }

        List<KeyValuePair<string, string>> secretHeaders = [];
        if (directive.TryGetProperty("secretHeaders", out var secretEl) && secretEl.ValueKind != JsonValueKind.Null)
        {
            if (ParseHeaders(secretEl, "secretHeaders", secretHeaders, ref headerCount, ref headerBytes) is { } failure)
            {
                return failure;
            }
        }

        string? transform = null;
        if (directive.TryGetProperty("transform", out var transformEl) && transformEl.ValueKind != JsonValueKind.Null)
        {
            if (transformEl.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid("The proxy transform field must be a string.");
            }

            var name = transformEl.GetString();
            if (!IsExportName(name))
            {
                return HostFailure.Invalid("The proxy transform export name is invalid.");
            }

            transform = name;
        }

        var idleTimeout = options.DefaultIdleTimeout;
        if (directive.TryGetProperty("idleTimeoutMs", out var idleEl) && idleEl.ValueKind != JsonValueKind.Null)
        {
            if (idleEl.ValueKind != JsonValueKind.Number
                || !idleEl.TryGetInt64(out var idleMs)
                || idleMs <= 0)
            {
                return HostFailure.Invalid("The proxy idleTimeoutMs field must be a positive integer.");
            }

            var requested = idleMs > int.MaxValue ? options.MaxIdleTimeout : TimeSpan.FromMilliseconds(idleMs);
            if (requested < options.MinIdleTimeout)
            {
                idleTimeout = options.MinIdleTimeout;
            }
            else if (requested > options.MaxIdleTimeout)
            {
                idleTimeout = options.MaxIdleTimeout;
            }
            else
            {
                idleTimeout = requested;
            }
        }

        return new ParsedProxyDirective(url, method, headers, secretHeaders, transform, idleTimeout, body);
    }

    private static HostFailure? ParseHeaders(
        JsonElement element,
        string fieldName,
        List<KeyValuePair<string, string>> target,
        ref int totalCount,
        ref int totalBytes)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return HostFailure.Invalid($"The proxy {fieldName} field must be an array of [name, value] pairs.");
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2)
            {
                return HostFailure.Invalid($"Each entry in {fieldName} must be a [name, value] pair.");
            }

            var nameEl = item[0];
            var valueEl = item[1];
            if (nameEl.ValueKind != JsonValueKind.String || valueEl.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid($"Header names and values in {fieldName} must be strings.");
            }

            var name = nameEl.GetString()!;
            var value = valueEl.GetString()!;

            totalCount++;
            if (totalCount > MaxHeaders)
            {
                return HostFailure.Limit($"A proxy request may include at most {MaxHeaders} headers.");
            }

            var nameBytes = Encoding.UTF8.GetByteCount(name);
            if (nameBytes is 0 or > MaxHeaderNameBytes || !IsValidHeaderName(name))
            {
                return HostFailure.Invalid("A proxy header name is invalid.");
            }

            var valueBytes = Encoding.UTF8.GetByteCount(value);
            if (valueBytes > MaxHeaderValueBytes)
            {
                return HostFailure.Limit($"A proxy header value exceeds {MaxHeaderValueBytes} bytes.");
            }

            if (!IsValidHeaderValue(value))
            {
                return HostFailure.Invalid("A proxy header value contains invalid characters.");
            }

            totalBytes += nameBytes + valueBytes;
            if (totalBytes > MaxTotalHeaderBytes)
            {
                return HostFailure.Limit($"Combined proxy headers exceed {MaxTotalHeaderBytes} bytes.");
            }

            target.Add(new KeyValuePair<string, string>(name, value));
        }

        return null;
    }

    internal static bool IsExportName(string? value) =>
        value is { Length: >= 1 and <= MaxExportNameLength }
        && value[0] is >= 'a' and <= 'z'
        && (value.Length == 1 || value.AsSpan(1).IndexOfAnyExcept(ExportTailChars) < 0);

    private static bool IsValidHeaderName(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
            if (!ok)
            {
                return false;
            }
        }

        return name.Length > 0;
    }

    private static bool IsValidHeaderValue(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\t')
            {
                continue;
            }

            if (c < 0x20 || c == 0x7F)
            {
                return false;
            }
        }

        return true;
    }
}
