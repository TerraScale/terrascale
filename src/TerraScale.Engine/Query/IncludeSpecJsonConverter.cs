using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

public sealed class IncludeSpecJsonConverter : JsonConverter<IncludeSpec>
{
    public override IncludeSpec? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return IncludeJson.FromShorthand(reader.GetString());
            case JsonTokenType.StartObject:
                using (var document = JsonDocument.ParseValue(ref reader))
                {
                    return IncludeJson.Parse(document.RootElement, options);
                }
            default:
                throw new JsonException(IncludeJson.ShapeMessage);
        }
    }

    public override void Write(Utf8JsonWriter writer, IncludeSpec value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        IncludeJson.Write(writer, value);
    }
}

internal static class IncludeJson
{
    public const string ShapeMessage =
        "Include entries must be a relation name like \"customer\" or an object like {\"relation\":\"customer\",\"limit\":5}.";

    public static IncludeSpec FromShorthand(string? text) => QueryShorthand.ParseInclude(text) switch
    {
        IncludeSpec include => include,
        QueryShorthandInvalid invalid => throw new JsonException(invalid.Message),
    };

    public static IncludeSpec Parse(JsonElement element, JsonSerializerOptions options) => element.ValueKind switch
    {
        JsonValueKind.String => FromShorthand(element.GetString()),
        JsonValueKind.Object => ParseObject(element, options),
        _ => throw new JsonException(ShapeMessage),
    };

    public static void Write(Utf8JsonWriter writer, IncludeSpec include)
    {
        writer.WriteStartObject();
        writer.WriteString("relation", include.Relation);
        if (include.As is { } alias)
        {
            writer.WriteString("as", alias);
        }

        if (include.Where is { } where)
        {
            writer.WritePropertyName("where");
            FilterJson.Write(writer, where);
        }

        if (include.Sort is { } sorts)
        {
            writer.WriteStartArray("sort");
            foreach (var sort in sorts)
            {
                SortJson.Write(writer, sort);
            }

            writer.WriteEndArray();
        }

        if (include.Limit is { } limit)
        {
            writer.WriteNumber("limit", limit);
        }

        if (include.Include is { } nested)
        {
            writer.WriteStartArray("include");
            foreach (var child in nested)
            {
                Write(writer, child);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static IncludeSpec ParseObject(JsonElement element, JsonSerializerOptions options)
    {
        string? relation = null;
        string? alias = null;
        FilterNode? where = null;
        List<SortSpec>? sort = null;
        int? limit = null;
        List<IncludeSpec>? include = null;
        foreach (var property in element.EnumerateObject())
        {
            var value = property.Value;
            if (Is(property.Name, "relation"))
            {
                relation = OptionalString(value, "relation");
            }
            else if (Is(property.Name, "as"))
            {
                alias = OptionalString(value, "as");
            }
            else if (Is(property.Name, "where"))
            {
                where = FilterJson.Parse(value);
            }
            else if (Is(property.Name, "sort"))
            {
                sort = value.ValueKind == JsonValueKind.Null ? null : ParseArray(value, "sort", SortJson.Parse);
            }
            else if (Is(property.Name, "limit"))
            {
                limit = ParseLimit(value, options);
            }
            else if (Is(property.Name, "include"))
            {
                include = value.ValueKind == JsonValueKind.Null ? null : ParseArray(value, "include", item => Parse(item, options));
            }
        }

        return string.IsNullOrWhiteSpace(relation)
            ? throw new JsonException("Include objects require a non-empty 'relation'.")
            : new IncludeSpec(relation, alias, where, sort, limit, include);
    }

    private static List<T> ParseArray<T>(JsonElement element, string name, Func<JsonElement, T> parse)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException($"Include '{name}' must be an array.");
        }

        var items = new List<T>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            items.Add(parse(item));
        }

        return items;
    }

    private static int? ParseLimit(JsonElement element, JsonSerializerOptions options)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number))
        {
            return number;
        }

        if (element.ValueKind == JsonValueKind.String
            && options.NumberHandling.HasFlag(JsonNumberHandling.AllowReadingFromString)
            && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new JsonException("Include 'limit' must be an integer.");
    }

    private static string? OptionalString(JsonElement element, string name) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Null => null,
        _ => throw new JsonException($"Include '{name}' must be a string."),
    };

    private static bool Is(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
}
