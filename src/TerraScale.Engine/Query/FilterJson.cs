using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Query;

internal static partial class FilterJson
{
    private const string SupportedFieldOperators =
        "eq, neq, gt, gte, lt, lte, in, notIn, contains, iContains, startsWith, endsWith, arrayContains, isNull, exists, relation";

    private const string SupportedLogicalOperators = "$and, $or, $not, $relation";

    private static readonly FrozenSet<string> CanonicalProperties =
        new[] { "op", "field", "fields", "value", "children", "relationName", "relationFilter", "args" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, FilterOperator> CanonicalOperators =
        Enum.GetValues<FilterOperator>().ToFrozenDictionary(static op => op.ToString(), static op => op, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, FilterOperator> FieldOperators = new Dictionary<string, FilterOperator>(StringComparer.OrdinalIgnoreCase)
    {
        ["eq"] = FilterOperator.Eq,
        ["neq"] = FilterOperator.Neq,
        ["gt"] = FilterOperator.Gt,
        ["gte"] = FilterOperator.Gte,
        ["lt"] = FilterOperator.Lt,
        ["lte"] = FilterOperator.Lte,
        ["in"] = FilterOperator.In,
        ["notIn"] = FilterOperator.NotIn,
        ["contains"] = FilterOperator.Contains,
        ["iContains"] = FilterOperator.IContains,
        ["startsWith"] = FilterOperator.StartsWith,
        ["endsWith"] = FilterOperator.EndsWith,
        ["arrayContains"] = FilterOperator.ArrayContains,
        ["isNull"] = FilterOperator.IsNull,
        ["exists"] = FilterOperator.Exists,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static FilterNode? Read(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("A filter must be a JSON object.");
        }

        using var document = JsonDocument.ParseValue(ref reader);
        return Parse(document.RootElement);
    }

    public static FilterNode? Parse(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var budget = new Budget();
        return ParseNode(element, 0, ref budget);
    }

    public static void Write(Utf8JsonWriter writer, FilterNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("op", node.Op.ToString());
        if (node.Field is { } field)
        {
            writer.WriteString("field", field);
        }

        if (node.Fields is { } fields)
        {
            writer.WriteStartArray("fields");
            foreach (var name in fields)
            {
                writer.WriteStringValue(name);
            }

            writer.WriteEndArray();
        }

        if (node.Value is { ValueKind: not JsonValueKind.Undefined } value)
        {
            writer.WritePropertyName("value");
            value.WriteTo(writer);
        }

        if (node.Children is { } children)
        {
            writer.WriteStartArray("children");
            foreach (var child in children)
            {
                if (child is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    Write(writer, child);
                }
            }

            writer.WriteEndArray();
        }

        if (node.RelationName is { } relationName)
        {
            writer.WriteString("relationName", relationName);
        }

        if (node.RelationFilter is { } relationFilter)
        {
            writer.WritePropertyName("relationFilter");
            Write(writer, relationFilter);
        }

        if (node.Args is { } args)
        {
            writer.WriteStartArray("args");
            foreach (var arg in args)
            {
                WriteExpression(writer, arg);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static FilterNode ParseNode(JsonElement element, int depth, ref Budget budget)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Each filter must be a JSON object.");
        }

        return IsCanonical(element) ? ParseCanonical(element, depth, ref budget) : ParseShorthand(element, depth, ref budget);
    }

    private static bool IsCanonical(JsonElement element)
    {
        var hasOp = false;
        var parsedOp = FilterOperator.And;
        var hasField = false;
        var hasChildren = false;
        var hasRelationName = false;
        var hasArgs = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!CanonicalProperties.Contains(property.Name))
            {
                return false;
            }

            if (Is(property.Name, "op"))
            {
                if (property.Value.ValueKind != JsonValueKind.String
                    || property.Value.GetString()?.Trim() is not { } text
                    || !CanonicalOperators.TryGetValue(text, out parsedOp))
                {
                    return false;
                }

                hasOp = true;
            }
            else if (Is(property.Name, "field") || Is(property.Name, "fields"))
            {
                hasField = true;
            }
            else if (Is(property.Name, "children"))
            {
                hasChildren = true;
            }
            else if (Is(property.Name, "relationName"))
            {
                hasRelationName = true;
            }
            else if (Is(property.Name, "args"))
            {
                hasArgs = true;
            }
        }

        if (!hasOp)
        {
            return false;
        }

        if (hasArgs)
        {
            return true;
        }

        return parsedOp switch
        {
            FilterOperator.And or FilterOperator.Or or FilterOperator.Not => hasChildren,
            FilterOperator.Relation => hasRelationName,
            _ => hasField,
        };
    }

    private static FilterNode ParseCanonical(JsonElement element, int depth, ref Budget budget)
    {
        budget.Enter(depth);
        var op = FilterOperator.And;
        string? field = null;
        JsonElement? value = null;
        List<FilterNode>? children = null;
        string? relationName = null;
        FilterNode? relationFilter = null;
        List<string>? fields = null;
        List<ExprNode>? args = null;
        var hasShortForm = false;
        foreach (var property in element.EnumerateObject())
        {
            var item = property.Value;
            if (Is(property.Name, "op"))
            {
                op = ParseCanonicalOperator(item);
                continue;
            }

            if (Is(property.Name, "args"))
            {
                args = ParseArgs(item, depth + 1, ref budget);
                continue;
            }

            hasShortForm = true;
            if (Is(property.Name, "fields"))
            {
                fields = ParseFieldList(item);
            }
            else if (Is(property.Name, "field"))
            {
                field = OptionalString(item, "field");
            }
            else if (Is(property.Name, "value"))
            {
                value = item.Clone();
            }
            else if (Is(property.Name, "children"))
            {
                children = item.ValueKind == JsonValueKind.Null ? null : ParseList(item, "children", depth + 1, ref budget);
            }
            else if (Is(property.Name, "relationName"))
            {
                relationName = OptionalString(item, "relationName");
            }
            else
            {
                relationFilter = item.ValueKind == JsonValueKind.Null ? null : ParseNode(item, depth + 1, ref budget);
            }
        }

        if (args is not null && hasShortForm)
        {
            throw new RequestShapeException($"Filter '{op}' uses 'args' together with 'field', 'fields', 'value', 'children' or 'relationName'; use one form.");
        }

        return new FilterNode(op, field, value, children, relationName, relationFilter, fields, args);
    }

    private static List<string> ParseFieldList(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array || element.EnumerateArray().Any(static f => f.ValueKind != JsonValueKind.String))
        {
            throw new JsonException("Filter 'fields' must be an array of field names.");
        }

        return [.. element.EnumerateArray().Select(static f => f.GetString()!)];
    }

    private static FilterOperator ParseCanonicalOperator(JsonElement element)
    {
        var text = element.ValueKind == JsonValueKind.String ? element.GetString()?.Trim() : null;
        return text is not null && CanonicalOperators.TryGetValue(text, out var op)
            ? op
            : throw new JsonException(
                $"Filter 'op' must be one of {string.Join(", ", Enum.GetNames<FilterOperator>())}.");
    }

    private static string? OptionalString(JsonElement element, string name) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Null => null,
        _ => throw new JsonException($"Filter '{name}' must be a string."),
    };

    private static List<FilterNode> ParseList(JsonElement element, string name, int depth, ref Budget budget)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException($"Filter '{name}' must be an array of filter objects.");
        }

        var nodes = new List<FilterNode>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            nodes.Add(ParseNode(item, depth, ref budget));
        }

        return nodes;
    }

    private static FilterNode ParseShorthand(JsonElement element, int depth, ref Budget budget)
    {
        var enumerator = element.EnumerateObject();
        if (!enumerator.MoveNext())
        {
            budget.Enter(depth);
            return new FilterNode(FilterOperator.And, Children: []);
        }

        var first = enumerator.Current;
        if (!enumerator.MoveNext())
        {
            return ParseEntry(first, depth, ref budget);
        }

        budget.Enter(depth);
        var children = new List<FilterNode>(4)
        {
            ParseEntry(first, depth + 1, ref budget),
            ParseEntry(enumerator.Current, depth + 1, ref budget),
        };
        while (enumerator.MoveNext())
        {
            children.Add(ParseEntry(enumerator.Current, depth + 1, ref budget));
        }

        return new FilterNode(FilterOperator.And, Children: children);
    }

    private static FilterNode ParseEntry(JsonProperty property, int depth, ref Budget budget)
    {
        var name = property.Name;
        if (name.StartsWith('$'))
        {
            return ParseLogical(name, property.Value, depth, ref budget);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new JsonException("Filter field names cannot be empty.");
        }

        var value = property.Value;
        return value.ValueKind switch
        {
            JsonValueKind.Object => ParseOperators(name, value, depth, ref budget),
            JsonValueKind.Array => throw new JsonException(
                $"Filter field '{name}' cannot take a bare array; use {{\"in\":[...]}} or {{\"arrayContains\":...}} instead."),
            JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null =>
                Leaf(FilterOperator.Eq, name, value, depth, ref budget),
            _ => throw new JsonException($"Filter field '{name}' has an unsupported value."),
        };
    }

    private static FilterNode ParseLogical(string name, JsonElement value, int depth, ref Budget budget)
    {
        if (Is(name, "$and") || Is(name, "$or"))
        {
            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException($"'{name}' requires an array of filter objects.");
            }

            budget.Enter(depth);
            var children = ParseList(value, name, depth + 1, ref budget);
            return new FilterNode(Is(name, "$and") ? FilterOperator.And : FilterOperator.Or, Children: children);
        }

        if (Is(name, "$not"))
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("'$not' requires a single filter object.");
            }

            budget.Enter(depth);
            return new FilterNode(FilterOperator.Not, Children: [ParseNode(value, depth + 1, ref budget)]);
        }

        if (Is(name, "$relation"))
        {
            return ParseRelationObject(value, depth, ref budget);
        }

        throw new JsonException($"Unknown filter operator '{name}'. Supported logical operators: {SupportedLogicalOperators}.");
    }

    private static FilterNode ParseRelationObject(JsonElement value, int depth, ref Budget budget)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'$relation' requires an object like {\"name\":\"customer\",\"where\":{...}}.");
        }

        string? relationName = null;
        JsonElement? where = null;
        foreach (var property in value.EnumerateObject())
        {
            if (Is(property.Name, "name"))
            {
                relationName = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : throw new JsonException("'$relation' name must be a string.");
            }
            else if (Is(property.Name, "where"))
            {
                where = property.Value;
            }
            else
            {
                throw new JsonException($"'$relation' does not support property '{property.Name}'; use 'name' and optional 'where'.");
            }
        }

        if (string.IsNullOrWhiteSpace(relationName))
        {
            throw new JsonException("'$relation' requires a non-empty 'name'.");
        }

        budget.Enter(depth);
        var filter = where is { ValueKind: not JsonValueKind.Null } nested ? ParseNode(nested, depth + 1, ref budget) : null;
        return new FilterNode(FilterOperator.Relation, RelationName: relationName, RelationFilter: filter);
    }

    private static FilterNode ParseOperators(string field, JsonElement value, int depth, ref Budget budget)
    {
        var enumerator = value.EnumerateObject();
        if (!enumerator.MoveNext())
        {
            throw new JsonException(
                $"Filter field '{field}' needs at least one operator, for example {{\"eq\":1}}. Supported operators: {SupportedFieldOperators}.");
        }

        var first = enumerator.Current;
        if (!enumerator.MoveNext())
        {
            return ParseOperator(field, first, depth, ref budget);
        }

        budget.Enter(depth);
        var children = new List<FilterNode>(4)
        {
            ParseOperator(field, first, depth + 1, ref budget),
            ParseOperator(field, enumerator.Current, depth + 1, ref budget),
        };
        while (enumerator.MoveNext())
        {
            children.Add(ParseOperator(field, enumerator.Current, depth + 1, ref budget));
        }

        return new FilterNode(FilterOperator.And, Children: children);
    }

    private static FilterNode ParseOperator(string field, JsonProperty property, int depth, ref Budget budget)
    {
        var key = property.Name.StartsWith('$') ? property.Name[1..] : property.Name;
        if (Is(key, "relation"))
        {
            return ParseFieldRelation(field, property.Value, depth, ref budget);
        }

        return FieldOperators.TryGetValue(key, out var op)
            ? Leaf(op, field, property.Value, depth, ref budget)
            : throw new JsonException(
                $"Unknown operator '{property.Name}' on filter field '{field}'. Supported operators: {SupportedFieldOperators}.");
    }

    private static FilterNode ParseFieldRelation(string field, JsonElement value, int depth, ref Budget budget)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.Null)
        {
            budget.Enter(depth);
            return new FilterNode(FilterOperator.Relation, RelationName: field);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"Operator 'relation' on '{field}' accepts true, null or a filter object.");
        }

        budget.Enter(depth);
        return new FilterNode(FilterOperator.Relation, RelationName: field, RelationFilter: ParseNode(value, depth + 1, ref budget));
    }

    private static FilterNode Leaf(FilterOperator op, string field, JsonElement value, int depth, ref Budget budget)
    {
        budget.Enter(depth);
        return new FilterNode(op, field, value.Clone());
    }

    private static bool Is(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);

    internal struct Budget
    {
        private int _nodes;

        public void Enter(int depth)
        {
            if (depth > QueryLimits.MaxFilterDepth)
            {
                throw new JsonException($"Filter nesting depth exceeds limit of {QueryLimits.MaxFilterDepth}.");
            }

            if (++_nodes > QueryLimits.MaxFilterNodes)
            {
                throw new JsonException($"Filter exceeds the maximum of {QueryLimits.MaxFilterNodes} nodes.");
            }
        }
    }
}
