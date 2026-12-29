using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Unicode;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace TerraScale.Hosting;

public static class AppUrlRules
{
    public const int MaxRequestBytes = 64 * 1024;
    private const string Api = "/api/";
    private static readonly SearchValues<char> FieldChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-");

    public readonly union BodyResult(string, HostingError);

    public static bool IsPageUrl([NotNullWhen(true)] string? value)
    {
        if (value is not { Length: > 0 and <= 2048 } || value[0] != '/' || value.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var pathEnd = value.AsSpan().IndexOfAny('?', '#');
        var pathLimit = pathEnd < 0 ? value.Length : pathEnd;
        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\\' or '#' or '"' or '<' or '>' or '{' or '}' or '|' or '^' or '`' || char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return false;
            }

            if (c == '%')
            {
                if (i + 2 >= value.Length || !char.IsAsciiHexDigit(value[i + 1]) || !char.IsAsciiHexDigit(value[i + 2]))
                {
                    return false;
                }

                if ((value[i + 1] == '0' && value[i + 2] == '0')
                    || (i < pathLimit && value[i + 1] == '5' && value[i + 2] is 'c' or 'C'))
                {
                    return false;
                }
            }
        }

        var pathPart = pathEnd < 0 ? value : value[..pathEnd];
        foreach (var segment in pathPart.Split('/'))
        {
            if (segment == ".." || string.Equals(segment, "%2e%2e", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, ".%2e", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "%2e.", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsField([NotNullWhen(true)] string? value) =>
        value is { Length: >= 1 and <= 63 } && char.IsAsciiLetterLower(value[0])
        && !value.AsSpan().ContainsAnyExcept(FieldChars);

    public static bool IsId([NotNullWhen(true)] string? value) =>
        value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);

    public static bool ApiPath(string path) => path.StartsWith(Api, StringComparison.Ordinal)
        || path.Length > 1 && path[1] != '_' && path.IndexOf('/', 1) is > 1 and var separator
        && path.AsSpan(separator).StartsWith(Api, StringComparison.Ordinal);

    public static bool AllowsPost(HttpRequest request, bool api)
    {
        var hasFetchSameOrigin = false;
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSites) && fetchSites.Count > 0)
        {
            if (fetchSites.Count > 1 || !string.Equals(fetchSites[0], "same-origin", StringComparison.Ordinal))
            {
                return false;
            }

            hasFetchSameOrigin = true;
        }

        if (request.Headers.Origin.Count > 1 || request.Headers.Referer.Count > 1)
        {
            return false;
        }

        var origin = request.Headers.Origin.Count == 1 ? request.Headers.Origin[0] ?? string.Empty : string.Empty;
        var referer = request.Headers.Referer.Count == 1 ? request.Headers.Referer[0] ?? string.Empty : string.Empty;
        if (origin.Length == 0 && referer.Length == 0)
        {
            return api || hasFetchSameOrigin;
        }

        if (!request.Host.HasValue || !Uri.TryCreate($"{request.Scheme}://{request.Host.Value}", UriKind.Absolute, out var expected))
        {
            return false;
        }

        if (origin.Length > 0)
        {
            return Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                && originUri.Scheme is "http" or "https"
                && originUri.UserInfo.Length == 0
                && originUri.PathAndQuery == "/"
                && originUri.Fragment.Length == 0
                && !origin.EndsWith('/')
                && Uri.Compare(originUri, expected, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
        }

        return Uri.TryCreate(referer, UriKind.Absolute, out var source)
            && source.Scheme is "http" or "https"
            && Uri.Compare(source, expected, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    public static async ValueTask<BodyResult> ReadPostAsync(
        HttpRequest request, Dictionary<string, string> fields, bool form, CancellationToken ct)
    {
        var contentType = request.ContentType;
        MediaTypeHeaderValue? type = null;
        if ((contentType is not null && (!MediaTypeHeaderValue.TryParse(contentType, out type) || !IsUtf8(type)))
            || (form && !request.HasFormContentType)
            || (!form && type?.MediaType.Value?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true))
        {
            return new HostingError(415, "unsupported_media_type", form
                ? "Submit a UTF-8 URL-encoded or multipart form without files."
                : "Send a UTF-8 request body without files.");
        }

        try
        {
            var length = (int?)request.ContentLength;
            var buffer = new byte[(length ?? MaxRequestBytes) + 1];
            var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            if (count > MaxRequestBytes)
            {
                return TooLarge();
            }

            if (length.HasValue && count != length.Value)
            {
                return HostingError.Invalid("The request body does not match Content-Length.");
            }

            if (!Utf8.IsValid(buffer.AsSpan(0, count)))
            {
                return HostingError.Invalid("The request body must contain valid UTF-8.");
            }

            if (!form)
            {
                return Encoding.UTF8.GetString(buffer, 0, count);
            }

            if (type!.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = new MemoryStream(buffer, 0, count, writable: false);
                return await ReadMultipartAsync(stream, type, fields, ct);
            }

            return ReadFields(buffer.AsSpan(0, count), fields, query: false)
                ? string.Empty
                : HostingError.Invalid("The form contains an invalid field name or UTF-8 value.");
        }
        catch (InvalidDataException)
        {
            return HostingError.Invalid("The multipart form is invalid.");
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            return HostingError.Invalid("The request body is incomplete or malformed.");
        }
    }

    public static bool ReadQuery(string query, Dictionary<string, string> fields) =>
        query.Length <= 1 || ReadFields(Encoding.UTF8.GetBytes(query[1..]), fields, query: true);

    private static async ValueTask<BodyResult> ReadMultipartAsync(
        MemoryStream stream, MediaTypeHeaderValue type, Dictionary<string, string> fields, CancellationToken ct)
    {
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (boundary is not { Length: > 0 and <= 128 })
        {
            return HostingError.Invalid("The multipart form boundary is missing or invalid.");
        }

        var reader = new MultipartReader(boundary, stream);
        while (await reader.ReadNextSectionAsync(ct) is { } section)
        {
            var disposition = section.GetContentDispositionHeader();
            if (disposition is null || !disposition.IsFormDisposition()
                || (section.ContentType is { } partType && (!MediaTypeHeaderValue.TryParse(partType, out var part)
                    || !part.MediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase) || !IsUtf8(part))))
            {
                return HostingError.Invalid("Only UTF-8 text fields are allowed. File uploads are unsupported.");
            }

            var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
            if (!IsField(name))
            {
                return HostingError.Invalid("The form contains an invalid field name.");
            }

            using var text = new StreamReader(section.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            fields[name!] = await text.ReadToEndAsync(ct);
        }

        return string.Empty;
    }

    private static bool IsUtf8(MediaTypeHeaderValue type) =>
        !type.Charset.HasValue || HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase);

    private static bool ReadFields(Span<byte> data, Dictionary<string, string> fields, bool query)
    {
        foreach (var range in data.Split((byte)'&'))
        {
            var pair = data[range];
            if (pair.IsEmpty)
            {
                continue;
            }

            var separator = pair.IndexOf((byte)'=');
            var name = Decode(separator < 0 ? pair : pair[..separator]);
            if (query && name == "datastar")
            {
                continue;
            }

            var value = separator < 0 ? string.Empty : Decode(pair[(separator + 1)..]);
            if (!IsField(name) || value is null)
            {
                return false;
            }

            fields[name!] = value;
        }

        return true;
    }

    private static string? Decode(Span<byte> data)
    {
        var written = 0;
        for (var i = 0; i < data.Length; i++)
        {
            var current = data[i];
            if (current == '%')
            {
                if (i + 2 >= data.Length || !Utf8Parser.TryParse(data.Slice(i + 1, 2), out current, out var read, 'X') || read != 2)
                {
                    return null;
                }

                i += 2;
            }
            else if (current == '+')
            {
                current = (byte)' ';
            }

            data[written++] = current;
        }

        var decoded = data[..written];
        return Utf8.IsValid(decoded) ? Encoding.UTF8.GetString(decoded) : null;
    }

    private static HostingError TooLarge() =>
        new(413, "request_too_large", $"The request body exceeds {MaxRequestBytes} bytes.");
}
