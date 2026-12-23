using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal sealed class ExpressionEntries : IReadOnlyList<string>
{
    private readonly object[] _items;

    private ExpressionEntries(object[] items) => _items = items;

    public int Count => _items.Length;

    public string this[int index] => _items[index] switch
    {
        string name => name,
        ComputedField computed => computed.As,
        _ => throw new InvalidOperationException("Unknown entry."),
    };

    public static JsonPropertyInfo[] WithComputed(JsonPropertyInfo[] properties) =>
        Replace(properties, "select", static owner => Select((QueryRequest)owner));

    public static JsonPropertyInfo[] WithGroups(JsonPropertyInfo[] properties) =>
        Replace(properties, "groupBy", static owner => GroupBy((AggregateRequest)owner));

    public static IReadOnlyList<string>? Select(QueryRequest request)
    {
        if (request.Computed is not { Count: > 0 } computed)
        {
            return request.Select;
        }
        var names = request.Select ?? [];
        var items = new object[names.Count + computed.Count];
        for (var i = 0; i < names.Count; i++)
        {
            items[i] = names[i];
        }
        for (var i = 0; i < computed.Count; i++)
        {
            items[names.Count + i] = computed[i] ?? throw new ArgumentException("Computed select entries cannot be null.", nameof(request));
        }
        return new ExpressionEntries(items);
    }

    public static IReadOnlyList<string>? GroupBy(AggregateRequest request)
    {
        if (request.Groups is not { Count: > 0 } groups)
        {
            return request.GroupBy;
        }
        var names = request.GroupBy ?? [];
        var items = new object[names.Count + groups.Count];
        for (var i = 0; i < names.Count; i++)
        {
            items[i] = names[i];
        }
        for (var i = 0; i < groups.Count; i++)
        {
            items[names.Count + i] = groups[i] switch
            {
                { Computed: { } computed } => computed,
                { Field: { } field } => field,
                _ => throw new ArgumentException("Aggregate groups need a field or an expression.", nameof(request)),
            };
        }
        return new ExpressionEntries(items);
    }

    public IEnumerator<string> GetEnumerator()
    {
        for (var i = 0; i < _items.Length; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        foreach (var item in _items)
        {
            switch (item)
            {
                case string name:
                    writer.WriteStringValue(name);
                    break;
                case ComputedField computed:
                    JsonSerializer.Serialize(writer, computed, SdkWireJsonContext.Default.ComputedField);
                    break;
                default:
                    throw new JsonException("Unknown entry.");
            }
        }
        writer.WriteEndArray();
    }

    private static JsonPropertyInfo[] Replace(JsonPropertyInfo[] properties, string name, Func<object, object?> get)
    {
        foreach (var property in properties)
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                property.Get = get;
                property.CustomConverter = ExpressionEntriesJsonConverter.Instance;
            }
        }
        return properties;
    }
}

internal sealed class ExpressionEntriesJsonConverter : JsonConverter<IReadOnlyList<string>>
{
    public static readonly ExpressionEntriesJsonConverter Instance = new();

    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected an array of names.");
        }
        var names = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                names.Add(reader.GetString()!);
                continue;
            }
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException("Entries must be names or {\"as\":...,\"expr\":...} objects.");
            }
            var computed = JsonSerializer.Deserialize(ref reader, SdkWireJsonContext.Default.ComputedField);
            names.Add(computed?.As ?? throw new JsonException("A computed entry needs 'as'."));
        }
        return names;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        if (value is ExpressionEntries entries)
        {
            entries.Write(writer);
            return;
        }
        writer.WriteStartArray();
        for (var i = 0; i < value.Count; i++)
        {
            writer.WriteStringValue(value[i]);
        }
        writer.WriteEndArray();
    }
}
