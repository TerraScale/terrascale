using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

public sealed class SortSpecJsonConverter : JsonConverter<SortSpec>
{
    public override SortSpec? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return SortJson.FromShorthand(reader.GetString());
            case JsonTokenType.StartObject:
                using (var document = JsonDocument.ParseValue(ref reader))
                {
                    return SortJson.Parse(document.RootElement);
                }
            default:
                throw new JsonException(SortJson.ShapeMessage);
        }
    }

    public override void Write(Utf8JsonWriter writer, SortSpec value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        SortJson.Write(writer, value);
    }
}

internal static class SortJson
{
    public const string ShapeMessage =
        "Sort entries must be a string like \"-createdAt\" or an object like {\"field\":\"createdAt\",\"direction\":\"Desc\"}.";

    private static readonly FrozenDictionary<string, SortDirection> Directions =
        Enum.GetValues<SortDirection>().ToFrozenDictionary(static d => d.ToString(), static d => d, StringComparer.OrdinalIgnoreCase);

    public static SortSpec Parse(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => FromShorthand(element.GetString()),
        JsonValueKind.Object => ParseObject(element),
        _ => throw new JsonException(ShapeMessage),
    };

    public static SortSpec FromShorthand(string? text) => QueryShorthand.ParseSort(text) switch
    {
        SortSpec sort => sort,
        QueryShorthandInvalid invalid => throw new JsonException(invalid.Message),
    };

    public static void Write(Utf8JsonWriter writer, SortSpec sort)
    {
        writer.WriteStartObject();
        writer.WriteString("field", sort.Field);
        writer.WriteString("direction", sort.Direction.ToString());
        writer.WriteEndObject();
    }

    private static SortSpec ParseObject(JsonElement element)
    {
        string? field = null;
        var direction = SortDirection.Asc;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, "field", StringComparison.OrdinalIgnoreCase))
            {
                field = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : throw new JsonException("Sort 'field' must be a string.");
            }
            else if (string.Equals(property.Name, "direction", StringComparison.OrdinalIgnoreCase))
            {
                direction = ParseDirection(property.Value);
            }
        }

        return string.IsNullOrWhiteSpace(field)
            ? throw new JsonException("Sort objects require a non-empty 'field'.")
            : new SortSpec(field, direction);
    }

    private static SortDirection ParseDirection(JsonElement element)
    {
        var text = element.ValueKind == JsonValueKind.String ? element.GetString()?.Trim() : null;
        return text is not null && Directions.TryGetValue(text, out var direction)
            ? direction
            : throw new JsonException("Sort 'direction' must be \"Asc\" or \"Desc\".");
    }
}
