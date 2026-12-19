using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal sealed record McpRequest(string Path, QueryString Query, byte[] Body, string? Project, string? Database, string? Bookmark, bool Bypass, KeyValuePair<string, string>[] Headers) : IHttpRequestBodyDetectionFeature
{
    public bool CanHaveBody => Body.Length > 0;
}

internal readonly union McpBindingResult(McpRequest, McpInvalid);

internal static class McpBinding
{
    private static readonly SearchValues<char> InvalidPath = SearchValues.Create("\\?#%{}");
    private static readonly string[] Forwarded = ["If-Match", "If-None-Match", "Idempotency-Key", "Last-Event-ID"];

    private static bool HasControl(string? value)
    {
        foreach (var ch in value.AsSpan())
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }
        return false;
    }

    public static McpBindingResult Bind(HttpContext parent, McpOperation op, JsonElement args, JsonElement options, string? keyProject)
    {
        var headers = parent.Request.Headers;
        var project = options.Text("project_id") ?? headers[McpPipeline.ProjectHeader].FirstOrDefault() ?? keyProject;
        var database = options.Text("database") ?? headers[McpPipeline.DatabaseHeader].FirstOrDefault();
        var bookmark = options.Text("bookmark") ?? headers[ReadCacheHeaders.BookmarkHeader].FirstOrDefault();
        if (HasControl(project) || HasControl(database) || HasControl(bookmark))
        {
            return new McpInvalid("Invalid context header.");
        }
        if (ReadHeaders(options.Field("headers")) is not { } forwarded)
        {
            return new McpInvalid($"headers accepts string values for {string.Join(", ", Forwarded)}.");
        }
        var base64 = options.Text("body_encoding") switch
        {
            null or "utf8" => false,
            "base64" => true,
            _ => (bool?)null,
        };
        if (base64 is not { } decode)
        {
            return new McpInvalid("body_encoding must be utf8 or base64.");
        }

        var path = op.Path;
        var pathArgs = args.Field("path");
        var queryArgs = args.Field("query");
        var flatPath = pathArgs.ValueKind == JsonValueKind.String && op.HasBodyField("path");
        var body = flatPath ? default : args.Field("body");
        Dictionary<string, string?>? query = null;
        Dictionary<string, JsonElement>? flat = null;
        if ((!flatPath && pathArgs.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
            || queryArgs.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.String))
        {
            return new McpInvalid("path and query must be objects.");
        }

        foreach (var key in op.PathNames)
        {
            var supplied = pathArgs.Field(key);
            if (supplied.ValueKind == JsonValueKind.Undefined)
            {
                supplied = args.Field(key);
            }
            var value = supplied.ValueKind == JsonValueKind.Undefined ? (key switch
            {
                "projectId" => project,
                "database" => database,
                _ => null,
            }) : supplied.ValueKind is JsonValueKind.String or JsonValueKind.Number ? supplied.ToString() : null;
            if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || HasControl(value)
                || value.AsSpan().ContainsAny(InvalidPath) || value is "." or ".."
                || (value.Contains('/') && (key != "key" || !path.EndsWith("/objects/{key}", StringComparison.Ordinal)
                    || value.Split('/').Any(segment => segment is "" or "." or ".."))))
            {
                return new McpInvalid(supplied.ValueKind == JsonValueKind.Undefined && key is "projectId" or "database"
                    ? $"Missing {key}. Pass it in arguments or select it with use_context and resend the returned headers."
                    : $"Missing or invalid path parameter: {key}");
            }
            if (key == "projectId")
            {
                project = value;
            }
            if (key == "database")
            {
                database = value;
            }
            path = path.Replace("{" + key + "}", value, StringComparison.Ordinal);
        }

        if (queryArgs.ValueKind == JsonValueKind.Object)
        {
            query = new(StringComparer.Ordinal);
            foreach (var field in queryArgs.EnumerateObject())
            {
                query[field.Name] = Format(field.Value);
            }
        }
        if (args.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in args.EnumerateObject())
            {
                var name = field.Name;
                if ((!flatPath && name is "path" or "body")
                    || (name == "query" && queryArgs.ValueKind == JsonValueKind.Object)
                    || op.PathNames.AsSpan().Contains(name))
                {
                    continue;
                }
                if (op.Method is "GET" or "HEAD" || op.QueryNames.AsSpan().Contains(name))
                {
                    (query ??= new(StringComparer.Ordinal)).TryAdd(name, Format(field.Value));
                }
                else
                {
                    (flat ??= new(StringComparer.Ordinal))[name] = field.Value;
                }
            }
        }
        var bytes = Array.Empty<byte>();
        if (flat is not null)
        {
            if (body.ValueKind != JsonValueKind.Undefined)
            {
                return new McpInvalid("Use either body or flat body fields.");
            }
            if (op.ContentType == "application/json")
            {
                bytes = JsonSerializer.SerializeToUtf8Bytes(flat, ServerJson.Options);
            }
            else
            {
                body = JsonSerializer.SerializeToElement(flat, ServerJson.Options);
            }
        }
        if (body.ValueKind != JsonValueKind.Undefined)
        {
            if (op.ContentType == "application/x-www-form-urlencoded" && body.ValueKind == JsonValueKind.Object)
            {
                bytes = Encoding.UTF8.GetBytes(QueryString.Create(body.EnumerateObject().Select(p => new KeyValuePair<string, string?>(p.Name, Format(p.Value)))).ToString().TrimStart('?'));
            }
            else
            {
                bytes = op.ContentType == "application/octet-stream" ? Encoding.UTF8.GetBytes(body.ToString()) : JsonMarshal.GetRawUtf8Value(body).ToArray();
            }
        }
        if (decode)
        {
            if (op.ContentType != "application/octet-stream" || body.ValueKind != JsonValueKind.String)
            {
                return new McpInvalid("body_encoding base64 needs a string body on a binary upload operation.");
            }
            try
            {
                bytes = Convert.FromBase64String(body.GetString()!);
            }
            catch (FormatException)
            {
                return new McpInvalid("body is not valid base64.");
            }
        }
        return new McpRequest(path, query is null ? QueryString.Empty : QueryString.Create(query), bytes, project, database, bookmark,
            options.Field("bypass_cache").ValueKind == JsonValueKind.True, forwarded);
    }

    private static KeyValuePair<string, string>[]? ReadHeaders(JsonElement headers)
    {
        if (headers.ValueKind == JsonValueKind.Undefined)
        {
            return [];
        }
        if (headers.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var result = new List<KeyValuePair<string, string>>();
        foreach (var header in headers.EnumerateObject())
        {
            var name = Array.Find(Forwarded, allowed => allowed.Equals(header.Name, StringComparison.OrdinalIgnoreCase));
            if (name is null || header.Value.ValueKind != JsonValueKind.String || header.Value.GetString() is not { Length: > 0 and <= 1024 } value || HasControl(value))
            {
                return null;
            }
            result.Add(new(name, value));
        }
        return [.. result];
    }

    private static string Format(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => string.Join(',', value.EnumerateArray().Select(Format)),
        JsonValueKind.String => value.GetString()!,
        _ => value.GetRawText(),
    };
}
