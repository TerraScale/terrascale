using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

public sealed class SelectEntries(IReadOnlyList<string> names, IReadOnlyList<ComputedField> computed) : IReadOnlyList<string>
{
    public IReadOnlyList<ComputedField> Computed { get; } = computed;

    public string this[int index] => names[index];

    public int Count => names.Count;

    public IEnumerator<string> GetEnumerator() => names.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public static bool HasComputed(IReadOnlyList<string>? select) => select is SelectEntries { Computed.Count: > 0 };
}

public sealed class SelectEntriesJsonConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new RequestShapeException("Select must be an array of field names or {\"as\":\"name\",\"expr\":{...}} entries.");
        }

        using var document = JsonDocument.ParseValue(ref reader);
        var names = new List<string>();
        List<ComputedField>? computed = null;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    names.Add(item.GetString()!);
                    break;
                case JsonValueKind.Object:
                    (computed ??= []).Add(ParseComputed(item));
                    break;
                case JsonValueKind.Undefined:
                case JsonValueKind.Array:
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Null:
                default:
                    throw new RequestShapeException("Select entries must be field names or {\"as\":\"name\",\"expr\":{...}} objects.");
            }
        }

        return computed is null ? names : new SelectEntries(names, computed);
    }

    internal static ComputedField ParseComputed(JsonElement item)
    {
        string? name = null;
        ExprNode? expr = null;
        foreach (var property in item.EnumerateObject())
        {
            if (string.Equals(property.Name, "as", StringComparison.OrdinalIgnoreCase))
            {
                name = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : throw new RequestShapeException("Computed entry 'as' must be a string.");
            }
            else if (string.Equals(property.Name, "expr", StringComparison.OrdinalIgnoreCase))
            {
                expr = FilterJson.ParseExpression(property.Value);
            }
            else
            {
                throw new RequestShapeException($"Computed entry has unknown property '{property.Name}'; it takes 'as' and 'expr'.");
            }
        }

        if (string.IsNullOrWhiteSpace(name) || !Identifiers.IsValidName(name))
        {
            throw new RequestShapeException("Computed entry needs 'as' with a valid name: a lowercase letter first, then letters, digits or underscores.");
        }
        return expr is null ? throw new RequestShapeException($"Computed entry '{name}' needs 'expr'.") : new ComputedField(name, expr);
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var name in value)
        {
            writer.WriteStringValue(name);
        }
        if (value is SelectEntries entries)
        {
            foreach (var field in entries.Computed)
            {
                writer.WriteStartObject();
                writer.WriteString("as", field.As);
                writer.WritePropertyName("expr");
                FilterJson.WriteExpression(writer, field.Expr);
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
    }
}

public sealed class GroupByEntries(IReadOnlyList<string> names, IReadOnlyList<ExprNode?> expressions) : IReadOnlyList<string>
{
    public IReadOnlyList<ExprNode?> Expressions { get; } = expressions;

    public string this[int index] => names[index];

    public int Count => names.Count;

    public IEnumerator<string> GetEnumerator() => names.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public static bool HasExpressions(IReadOnlyList<string>? groupBy) => groupBy is GroupByEntries;

    public static ExprNode? ExpressionAt(IReadOnlyList<string> groupBy, int index) =>
        groupBy is GroupByEntries entries ? entries.Expressions[index] : null;
}

public sealed class GroupByEntriesJsonConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new RequestShapeException("GroupBy must be an array of field names or {\"as\":\"name\",\"expr\":{...}} entries.");
        }

        using var document = JsonDocument.ParseValue(ref reader);
        var names = new List<string>();
        var expressions = new List<ExprNode?>();
        var any = false;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                names.Add(item.GetString()!);
                expressions.Add(null);
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new RequestShapeException("GroupBy entries must be field names or {\"as\":\"name\",\"expr\":{...}} objects.");
            }
            var computed = SelectEntriesJsonConverter.ParseComputed(item);
            names.Add(computed.As);
            expressions.Add(computed.Expr);
            any = true;
        }

        return any ? new GroupByEntries(names, expressions) : names;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        for (var i = 0; i < value.Count; i++)
        {
            if (GroupByEntries.ExpressionAt(value, i) is { } expr)
            {
                writer.WriteStartObject();
                writer.WriteString("as", value[i]);
                writer.WritePropertyName("expr");
                FilterJson.WriteExpression(writer, expr);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteStringValue(value[i]);
            }
        }
        writer.WriteEndArray();
    }
}
