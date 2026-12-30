using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Guest;

public sealed record HeaderPair(string Name, string Value);
public sealed record RequestTenant(string Id, string ExternalId, string? Slug);
public sealed record RequestUser(string Id, string? Email);

public sealed record UploadedFile(
    string Field,
    string FileName,
    string Key,
    string Bucket,
    long SizeBytes,
    string Sha256,
    string ContentType);

public sealed record ResponseCookie(
    string Name,
    string Value,
    string? Path = null,
    string? Domain = null,
    int? MaxAge = null,
    bool? HttpOnly = null,
    bool? Secure = null,
    string? SameSite = null);

public sealed class AppRequest
{
    private readonly Dictionary<string, string> routeParams;
    private Dictionary<string, string>? parsedQuery;
    private Dictionary<string, string>? parsedForm;

    internal AppRequest(
        string id,
        string method,
        string path,
        string query,
        IReadOnlyList<HeaderPair> headers,
        IReadOnlyDictionary<string, string> cookies,
        string host,
        string scheme,
        string mount,
        string ip,
        string app,
        string version,
        RequestTenant? tenant,
        RequestUser? user,
        IReadOnlyList<UploadedFile> uploads,
        IReadOnlyDictionary<string, string> fields,
        string time,
        ReadOnlyMemory<byte> body,
        Dictionary<string, string>? routeParams = null)
    {
        Id = id;
        Method = method;
        Path = path;
        Query = query;
        Headers = headers;
        Cookies = cookies;
        Host = host;
        Scheme = scheme;
        Mount = mount;
        Ip = ip;
        App = app;
        Version = version;
        Tenant = tenant;
        User = user;
        Uploads = uploads;
        Fields = fields;
        Time = time;
        Body = body;
        this.routeParams = routeParams ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public string Id { get; }
    public string Method { get; }
    public string Path { get; }
    public string Query { get; }
    public IReadOnlyList<HeaderPair> Headers { get; }
    public IReadOnlyDictionary<string, string> Cookies { get; }
    public string Host { get; }
    public string Scheme { get; }
    public string Mount { get; }
    public string Ip { get; }
    public string App { get; }
    public string Version { get; }
    public RequestTenant? Tenant { get; }
    public RequestUser? User { get; }
    public IReadOnlyList<UploadedFile> Uploads { get; }
    public IReadOnlyDictionary<string, string> Fields { get; }
    public string Time { get; }
    public ReadOnlyMemory<byte> Body { get; }
    public IReadOnlyDictionary<string, string> Params => routeParams;

    public string BodyText => Body.IsEmpty ? "" : Encoding.UTF8.GetString(Body.Span);

    public string? Header(string name)
    {
        for (var i = 0; i < Headers.Count; i++)
        {
            if (string.Equals(Headers[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return Headers[i].Value;
            }
        }

        return null;
    }

    public string Param(string name, string fallback = "") =>
        routeParams.TryGetValue(name, out var value) ? value : fallback;

    public string QueryParam(string name, string fallback = "")
    {
        parsedQuery ??= ParseFormEncoded(Query);
        return parsedQuery.TryGetValue(name, out var value) ? value : fallback;
    }

    public string AutoUpdateScript(uint? idle = null, uint? every = null, string? nonce = null)
    {
        var mount = System.Net.WebUtility.HtmlEncode(Mount.TrimEnd('/'));
        var tag = $"<script defer src=\"{mount}/_ts/u.js\"";
        if (idle.HasValue) tag += $" data-idle=\"{idle}\"";
        if (every.HasValue) tag += $" data-every=\"{every}\"";
        if (!string.IsNullOrEmpty(nonce)) tag += $" nonce=\"{System.Net.WebUtility.HtmlEncode(nonce)}\"";
        return tag + "></script>";
    }

    public string SignInUrl => Mount + "/_auth/login";
    public string SignOutUrl => Mount + "/_auth/logout";
    public AppResponse RequireUser(Func<RequestUser, AppResponse> handler) =>
        User is { } user ? handler(user) : AppResponse.Unauthorized("unauthorized");

    public string FormField(string name, string fallback = "")
    {
        if (Fields.TryGetValue(name, out var multipart))
        {
            return multipart;
        }

        parsedForm ??= ParseFormEncoded(BodyText);
        return parsedForm.TryGetValue(name, out var value) ? value : fallback;
    }

    public JsonResult ReadJson()
    {
        if (Body.IsEmpty)
        {
            return HostError.Invalid("Request body is empty.");
        }

        try
        {
            using var doc = JsonDocument.Parse(Body, GuestJson.DocumentOptions);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return HostError.Invalid("Request body is not valid JSON.");
        }
    }

    public DecodedResult<T> ReadJson<T>(JsonTypeInfo<T> typeInfo) =>
        Body.IsEmpty
            ? HostError.Invalid("Request body is empty.")
            : GuestJson.Deserialize(Body.Span, typeInfo);

    internal AppRequest WithParams(Dictionary<string, string> matched) =>
        new(Id, Method, Path, Query, Headers, Cookies, Host, Scheme, Mount, Ip, App, Version, Tenant, User, Uploads, Fields, Time, Body, matched);

    internal static AppRequest FromMeta(JsonElement meta, ReadOnlyMemory<byte> body)
    {
        var headers = new List<HeaderPair>();
        if (meta.TryGetProperty("headers", out var headersEl) && headersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var pair in headersEl.EnumerateArray())
            {
                if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2)
                {
                    headers.Add(new HeaderPair(pair[0].GetString() ?? "", pair[1].GetString() ?? ""));
                }
            }
        }

        var cookies = ReadStringMap(meta, "cookies");
        var fields = ReadStringMap(meta, "fields");

        var uploads = new List<UploadedFile>();
        if (meta.TryGetProperty("uploads", out var uploadsEl) && uploadsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in uploadsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                uploads.Add(new UploadedFile(
                    GuestJson.GetString(item, "field"),
                    GuestJson.GetString(item, "fileName"),
                    GuestJson.GetString(item, "key"),
                    GuestJson.GetString(item, "bucket"),
                    GuestJson.GetInt64(item, "sizeBytes"),
                    GuestJson.GetString(item, "sha256"),
                    GuestJson.GetString(item, "contentType")));
            }
        }

        var tenant = ParseTenant(meta);
        var user = ParseUser(meta);

        return new AppRequest(
            GuestJson.GetString(meta, "id"),
            GuestJson.GetString(meta, "method", "GET"),
            GuestJson.GetString(meta, "path", "/"),
            GuestJson.GetString(meta, "query"),
            headers,
            cookies,
            GuestJson.GetString(meta, "host"),
            GuestJson.GetString(meta, "scheme", "https"),
            GuestJson.GetString(meta, "mount"),
            GuestJson.GetString(meta, "ip"),
            GuestJson.GetString(meta, "app"),
            GuestJson.GetString(meta, "version"),
            tenant,
            user,
            uploads,
            fields,
            GuestJson.GetString(meta, "time"),
            body);
    }

    internal static RequestTenant? ParseTenant(JsonElement parent)
    {
        if (!parent.TryGetProperty("tenant", out var el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new RequestTenant(
            GuestJson.GetString(el, "id"),
            GuestJson.GetString(el, "externalId"),
            GuestJson.GetOptionalString(el, "slug"));
    }

    internal static RequestUser? ParseUser(JsonElement parent)
    {
        if (!parent.TryGetProperty("user", out var el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new RequestUser(
            GuestJson.GetString(el, "id"),
            GuestJson.GetOptionalString(el, "email"));
    }

    private static Dictionary<string, string> ReadStringMap(JsonElement meta, string propName)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (meta.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                map[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString();
            }
        }

        return map;
    }

    private static Dictionary<string, string> ParseFormEncoded(string input)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(input))
        {
            return map;
        }

        var parts = input.Split('&', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var eq = part.IndexOf('=');
            if (eq < 0)
            {
                map[DecodeUrlComponent(part)] = "";
            }
            else
            {
                map[DecodeUrlComponent(part[..eq])] = DecodeUrlComponent(part[(eq + 1)..]);
            }
        }

        return map;
    }

    private static string DecodeUrlComponent(string text) =>
        Uri.UnescapeDataString(text.Replace('+', ' '));
}

public sealed class AppResponse
{
    private readonly List<HeaderPair> headers = [];
    private readonly List<ResponseCookie> cookies = [];

    public int Status { get; private set; } = 200;
    public ReadOnlyMemory<byte> Body { get; private set; } = ReadOnlyMemory<byte>.Empty;
    public IReadOnlyList<HeaderPair> Headers => headers;
    public IReadOnlyList<ResponseCookie> Cookies => cookies;
    internal Action<Utf8JsonWriter>? Directive { get; private set; }

    public AppResponse Cors(string origin, string methods, string allowHeaders, string exposeHeaders)
    {
        if (origin != "*") WithHeader("Vary", "Origin");
        return WithHeader("Access-Control-Allow-Origin", origin)
            .WithHeader("Access-Control-Allow-Methods", methods)
            .WithHeader("Access-Control-Allow-Headers", allowHeaders)
            .WithHeader("Access-Control-Expose-Headers", exposeHeaders);
    }

    public AppResponse Cache(int seconds, params string[] tags)
    {
        WithHeader("Cache-Control", $"public, s-maxage={seconds}");
        return tags.Length == 0 ? this : WithHeader("X-TS-Cache-Tags", string.Join(",", tags));
    }

    public AppResponse WithStatus(int status)
    {
        Status = status;
        return this;
    }

    public AppResponse WithHeader(string name, string value)
    {
        headers.Add(new HeaderPair(name, value));
        return this;
    }

    public AppResponse WithCookie(ResponseCookie cookie)
    {
        cookies.Add(cookie);
        return this;
    }

    public AppResponse WithBody(ReadOnlyMemory<byte> body)
    {
        Body = body;
        return this;
    }

    public static AppResponse Text(string text, int status = 200) =>
        new AppResponse { Status = status, Body = Encoding.UTF8.GetBytes(text) }
            .WithHeader("content-type", "text/plain; charset=utf-8");

    public static AppResponse Html(string html, int status = 200) =>
        new AppResponse { Status = status, Body = Encoding.UTF8.GetBytes(html) }
            .WithHeader("content-type", "text/html; charset=utf-8");

    public static AppResponse Json(Action<Utf8JsonWriter> write, int status = 200) =>
        new AppResponse { Status = status, Body = GuestJson.WriteBytes(write) }
            .WithHeader("content-type", "application/json; charset=utf-8");

    public static AppResponse Json<T>(T value, JsonTypeInfo<T> typeInfo, int status = 200) =>
        new AppResponse { Status = status, Body = GuestJson.Serialize(value, typeInfo) }
            .WithHeader("content-type", "application/json; charset=utf-8");

    public static AppResponse JsonRaw(string json, int status = 200) =>
        new AppResponse { Status = status, Body = Encoding.UTF8.GetBytes(json) }
            .WithHeader("content-type", "application/json; charset=utf-8");

    public static AppResponse Bytes(ReadOnlyMemory<byte> bytes, string contentType = "application/octet-stream", int status = 200) =>
        new AppResponse { Status = status, Body = bytes }
            .WithHeader("content-type", contentType);

    public static AppResponse Redirect(string location, int status = 303) =>
        new AppResponse { Status = status }
            .WithHeader("location", location);

    public static AppResponse NoContent() => new() { Status = 204 };
    public static AppResponse BadRequest(string message = "Bad request") => Text(message, 400);
    public static AppResponse Unauthorized(string message = "Unauthorized") => Text(message, 401);
    public static AppResponse Forbidden(string message = "Forbidden") => Text(message, 403);
    public static AppResponse NotFound(string message = "Not found") => Text(message, 404);
    public static AppResponse InternalError(string message = "Internal error") => Text(message, 500);

    public static AppResponse Live(LiveBuilder builder) =>
        new() { Status = 200, Directive = builder.WriteDirective };

    public static AppResponse Proxy(ProxyBuilder builder) =>
        new() { Status = 200, Body = builder.RequestBody, Directive = builder.WriteDirective };

    public static AppResponse Socket(SocketBuilder builder) =>
        new() { Status = 200, Directive = builder.WriteDirective };

    public byte[] EncodeFrame() =>
        AbiFrame.Encode(WriteMeta, Body.Span);

    private void WriteMeta(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("status", Status);
        writer.WriteStartArray("headers");
        for (var i = 0; i < headers.Count; i++)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(headers[i].Name);
            writer.WriteStringValue(headers[i].Value);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("cookies");
        for (var i = 0; i < cookies.Count; i++)
        {
            var c = cookies[i];
            writer.WriteStartObject();
            writer.WriteString("name", c.Name);
            writer.WriteString("value", c.Value);
            if (c.Path is not null)
            {
                writer.WriteString("path", c.Path);
            }

            if (c.Domain is not null)
            {
                writer.WriteString("domain", c.Domain);
            }

            if (c.MaxAge is { } maxAge)
            {
                writer.WriteNumber("maxAge", maxAge);
            }

            if (c.HttpOnly is { } httpOnly)
            {
                writer.WriteBoolean("httpOnly", httpOnly);
            }

            if (c.Secure is { } secure)
            {
                writer.WriteBoolean("secure", secure);
            }

            if (c.SameSite is not null)
            {
                writer.WriteString("sameSite", c.SameSite);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (Directive is not null)
        {
            writer.WritePropertyName("directive");
            Directive(writer);
        }

        writer.WriteEndObject();
    }
}

public sealed class Router
{
    private readonly List<RouteEntry> routes = [];
    private Func<AppRequest, AppResponse>? fallback;

    public Router Get(string pattern, Func<AppRequest, AppResponse> handler) => Map("GET", pattern, handler);
    public Router Post(string pattern, Func<AppRequest, AppResponse> handler) => Map("POST", pattern, handler);
    public Router Put(string pattern, Func<AppRequest, AppResponse> handler) => Map("PUT", pattern, handler);
    public Router Patch(string pattern, Func<AppRequest, AppResponse> handler) => Map("PATCH", pattern, handler);
    public Router Delete(string pattern, Func<AppRequest, AppResponse> handler) => Map("DELETE", pattern, handler);
    public Router Head(string pattern, Func<AppRequest, AppResponse> handler) => Map("HEAD", pattern, handler);
    public Router Options(string pattern, Func<AppRequest, AppResponse> handler) => Map("OPTIONS", pattern, handler);

    public Router Map(string method, string pattern, Func<AppRequest, AppResponse> handler)
    {
        routes.Add(new RouteEntry(method.ToUpperInvariant(), SplitSegments(pattern), handler));
        return this;
    }

    public Router Fallback(Func<AppRequest, AppResponse> handler)
    {
        fallback = handler;
        return this;
    }

    public AppResponse Dispatch(AppRequest request)
    {
        var pathSegments = SplitSegments(request.Path);
        var method = request.Method.ToUpperInvariant();
        List<string>? allowedMethods = null;

        for (var i = 0; i < routes.Count; i++)
        {
            var route = routes[i];
            if (!TryMatch(route.Segments, pathSegments, out var matched))
            {
                continue;
            }

            if (route.Method == method || (method == "HEAD" && route.Method == "GET"))
            {
                var bound = matched.Count > 0 ? request.WithParams(matched) : request;
                return route.Handler(bound);
            }

            allowedMethods ??= [];
            if (!allowedMethods.Contains(route.Method))
            {
                allowedMethods.Add(route.Method);
            }
        }

        if (allowedMethods is { Count: > 0 })
        {
            return AppResponse.Text("Method not allowed", 405)
                .WithHeader("allow", string.Join(", ", allowedMethods));
        }

        return fallback is not null ? fallback(request) : AppResponse.NotFound();
    }

    private static string[] SplitSegments(string path)
    {
        var trimmed = path.Trim('/');
        return trimmed.Length == 0 ? [] : trimmed.Split('/');
    }

    private static bool TryMatch(string[] pattern, string[] actual, out Dictionary<string, string> matched)
    {
        matched = new Dictionary<string, string>(StringComparer.Ordinal);
        var p = 0;
        var a = 0;
        while (p < pattern.Length && a < actual.Length)
        {
            var seg = pattern[p];
            if (seg.Length > 1 && seg[0] == '*')
            {
                matched[seg[1..]] = string.Join('/', actual[a..]);
                return true;
            }

            if (seg.Length > 1 && seg[0] == ':')
            {
                matched[seg[1..]] = Uri.UnescapeDataString(actual[a]);
            }
            else if (!string.Equals(seg, actual[a], StringComparison.Ordinal))
            {
                return false;
            }

            p++;
            a++;
        }

        if (p == pattern.Length && a == actual.Length)
        {
            return true;
        }

        if (p == pattern.Length - 1 && pattern[p].Length > 1 && pattern[p][0] == '*' && a == actual.Length)
        {
            matched[pattern[p][1..]] = "";
            return true;
        }

        return false;
    }

    private sealed record RouteEntry(string Method, string[] Segments, Func<AppRequest, AppResponse> Handler);
}
