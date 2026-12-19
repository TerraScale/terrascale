using System.Buffers.Text;
using System.Text;
using System.Text.Unicode;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace TerraScale.Hosting;

public readonly union AppRequestResult(AppRequest, HostingError);

public static class AppRequestReader
{
    private const string Actions = "/_actions/";
    private const string Events = "/_events";
    private const string Api = "/api/";

    internal static bool ApiPath(string path) => path.StartsWith(Api, StringComparison.Ordinal)
        || path.Length > 1 && path[1] != '_' && path.IndexOf('/', 1) is > 1 and var separator
        && path.AsSpan(separator).StartsWith(Api, StringComparison.Ordinal);

    public static async ValueTask<AppRequestResult> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var path = request.Path.HasValue ? request.Path.Value : "/";
        var post = HttpMethods.IsPost(request.Method);
        var actionRoute = path.StartsWith(Actions, StringComparison.Ordinal);
        var api = ApiPath(path);
        var events = path == Events;
        var read = HttpMethods.IsGet(request.Method) || (!events && HttpMethods.IsHead(request.Method));
        if (post ? !actionRoute && !api : !read || actionRoute)
        {
            return new HostingError(405, "method_not_allowed", "Use GET for pages and events, or POST to /_actions/{action} or /api/.");
        }

        var action = actionRoute ? path[Actions.Length..] : string.Empty;
        if (actionRoute && !AppValidation.IsField(action))
        {
            return HostingError.Invalid("The form action name is invalid.");
        }

        if (post && !AllowsPost(request, api))
        {
            return new HostingError(403, "origin_denied", "Send browser submissions from the same application origin.");
        }

        if (request.ContentLength > HostingLimits.MaxRequestBytes)
        {
            return TooLarge();
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var query = request.QueryString.Value ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(query) > HostingLimits.MaxRequestBytes || !ReadQuery(query, fields))
        {
            return HostingError.Invalid("Use a valid UTF-8 query with lowercase field names.");
        }

        if (actionRoute || events)
        {
            var page = fields.GetValueOrDefault("page", "/");
            if (!AppValidation.IsPageUrl(page))
            {
                return HostingError.Invalid("The page must be a local URL starting with /.");
            }

            fields.Clear();
            var separator = page.IndexOf('?');
            if (separator >= 0 && !ReadQuery(page[separator..], fields))
            {
                return HostingError.Invalid("The page query contains an invalid field or UTF-8 value.");
            }

            var pagePath = separator < 0 ? page : page[..separator];
            if (pagePath.Contains("%00", StringComparison.Ordinal))
            {
                return HostingError.Invalid("The page path cannot contain a null character.");
            }

            path = PathString.FromUriComponent(pagePath).Value!;
            if (ApiPath(path) || path.StartsWith(Actions, StringComparison.Ordinal) || path == Events)
            {
                return HostingError.Invalid("Choose an application page for actions and events.");
            }
        }
        else if (!api && !AppValidation.IsPageUrl(new PathString(path).ToUriComponent() + query))
        {
            return HostingError.Invalid("The application page URL is invalid.");
        }

        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!post)
        {
            return new AppRequest("GET", path, action, fields, state, string.Empty);
        }

        try
        {
            var result = await ReadPostAsync(request, fields, actionRoute, ct);
            return result switch
            {
                string body => new AppRequest("POST", path, action, fields, state, body),
                HostingError error => error,
            };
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

    internal static bool AllowsPost(HttpRequest request, bool api)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site is not ("" or "same-origin"))
        {
            return false;
        }

        var origin = request.Headers.Origin.ToString();
        var referer = request.Headers.Referer.ToString();
        if (origin.Length == 0 && referer.Length == 0)
        {
            return api || site == "same-origin";
        }

        if (!request.Host.HasValue || !Uri.TryCreate($"{request.Scheme}://{request.Host.Value}", UriKind.Absolute, out var expected))
        {
            return false;
        }

        return origin.Length > 0
            ? string.Equals(origin, expected.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            : Uri.TryCreate(referer, UriKind.Absolute, out var source)
                && Uri.Compare(source, expected, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    internal readonly union BodyResult(string, HostingError);

    internal static async ValueTask<BodyResult> ReadPostAsync(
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
            var buffer = new byte[(length ?? HostingLimits.MaxRequestBytes) + 1];
            var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            if (count > HostingLimits.MaxRequestBytes)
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
            if (!AppValidation.IsField(name))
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

    internal static bool ReadQuery(string query, Dictionary<string, string> fields) =>
        query.Length <= 1 || ReadFields(Encoding.UTF8.GetBytes(query[1..]), fields, query: true);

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
            if (!AppValidation.IsField(name) || value is null)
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
        new(413, "request_too_large", $"The request body exceeds {HostingLimits.MaxRequestBytes} bytes.");
}
