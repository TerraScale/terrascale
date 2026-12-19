using System.Buffers;
using System.Text.Json;

namespace TerraScale.Server.Features.Mcp;

internal static class McpSchema
{
    private const int MaxDepth = 6;
    private const int MaxOptionalFields = 8;

    public static JsonElement Inline(JsonElement schema, JsonElement schemas)
    {
        if (schema.ValueKind == JsonValueKind.Undefined)
        {
            return schema;
        }
        var output = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(output))
        {
            Write(writer, schema, schemas, 0, new HashSet<string>(StringComparer.Ordinal));
        }
        return JsonElement.Parse(output.WrittenSpan);
    }

    public static object? Example(JsonElement node, JsonElement schemas, string? name = null, int depth = 0)
    {
        if (node.Text("$ref") is { } reference)
        {
            return depth >= MaxDepth ? new { } : Example(schemas.Field(Name(reference)), schemas, name, depth + 1);
        }
        if (node.Field("examples") is { ValueKind: JsonValueKind.Array } examples && examples.GetArrayLength() > 0)
        {
            return examples[0];
        }
        foreach (var key in (ReadOnlySpan<string>)["const", "example", "default"])
        {
            if (node.Field(key) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value)
            {
                return value;
            }
        }
        if (node.Field("enum") is { ValueKind: JsonValueKind.Array } choices
            && choices.EnumerateArray().FirstOrDefault(c => c.ValueKind != JsonValueKind.Null) is { ValueKind: not JsonValueKind.Undefined } choice)
        {
            return choice;
        }
        foreach (var key in (ReadOnlySpan<string>)["oneOf", "anyOf", "allOf"])
        {
            if (node.Field(key) is { ValueKind: JsonValueKind.Array } options
                && options.EnumerateArray().FirstOrDefault(o => Type(o, schemas) != "null") is { ValueKind: JsonValueKind.Object } option)
            {
                return Example(option, schemas, name, depth + 1);
            }
        }
        return Type(node, schemas) switch
        {
            "object" when depth < MaxDepth && node.Field("properties") is { ValueKind: JsonValueKind.Object } fields => Fields(node, fields, schemas, depth),
            "array" when depth < MaxDepth => new[] { Example(node.Field("items"), schemas, null, depth + 1) },
            "array" => Array.Empty<object>(),
            "integer" or "number" => 1,
            "boolean" => false,
            "string" => Text(node.Text("format"), name),
            _ => new { },
        };
    }

    private static Dictionary<string, object?> Fields(JsonElement node, JsonElement fields, JsonElement schemas, int depth)
    {
        var required = node.Field("required") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(r => r.GetString()).ToHashSet(StringComparer.Ordinal)
            : [];
        return fields.EnumerateObject()
            .Where(p => required.Count == 0 || required.Contains(p.Name))
            .Take(required.Count == 0 ? MaxOptionalFields : int.MaxValue)
            .ToDictionary(p => p.Name, p => Example(p.Value, schemas, p.Name, depth + 1), StringComparer.Ordinal);
    }

    private static string Text(string? format, string? name) => (format, name) switch
    {
        ("email", _) => "user@example.com",
        ("uri" or "url", _) => "https://example.com/callback",
        ("date-time", _) => "2026-01-01T00:00:00Z",
        ("date", _) => "2026-01-01",
        ("uuid", _) => "00000000-0000-0000-0000-000000000000",
        (_, { } field) when field.Contains("email", StringComparison.OrdinalIgnoreCase) => "user@example.com",
        (_, { } field) when field.EndsWith("url", StringComparison.OrdinalIgnoreCase) || field.EndsWith("uri", StringComparison.OrdinalIgnoreCase) => "https://example.com/callback",
        (_, { } field) when field.Contains("password", StringComparison.OrdinalIgnoreCase) => "use-a-long-unique-passphrase",
        _ => "example",
    };

    private static string? Type(JsonElement node, JsonElement schemas)
    {
        if (node.Text("$ref") is { } reference)
        {
            node = schemas.Field(Name(reference));
        }
        return node.Field("type") switch
        {
            { ValueKind: JsonValueKind.String } type => type.GetString(),
            { ValueKind: JsonValueKind.Array } types => types.EnumerateArray().Select(t => t.GetString()).FirstOrDefault(t => t != "null") ?? "null",
            _ => node.Field("properties").ValueKind == JsonValueKind.Object ? "object" : null,
        };
    }

    private static string Name(string reference) => reference[(reference.LastIndexOf('/') + 1)..];

    private static void Write(Utf8JsonWriter writer, JsonElement node, JsonElement schemas, int depth, HashSet<string> trail)
    {
        if (node.ValueKind == JsonValueKind.Object && node.Text("$ref") is { } reference)
        {
            var name = Name(reference);
            var target = schemas.Field(name);
            if (target.ValueKind == JsonValueKind.Object && depth < MaxDepth && trail.Add(name))
            {
                Write(writer, target, schemas, depth + 1, trail);
                trail.Remove(name);
                return;
            }
            writer.WriteStartObject();
            writer.WriteString("type"u8, "object"u8);
            writer.WriteString("title"u8, name);
            writer.WriteEndObject();
            return;
        }
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in node.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value, schemas, depth, trail);
                }
                writer.WriteEndObject();
                return;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in node.EnumerateArray())
                {
                    Write(writer, item, schemas, depth, trail);
                }
                writer.WriteEndArray();
                return;
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                return;
            case JsonValueKind.String:
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                node.WriteTo(writer);
                return;
        }
    }
}
