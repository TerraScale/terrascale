using System.Collections.Frozen;
using System.Text.Json;

namespace TerraScale.Engine.Query;

internal static partial class FilterJson
{
    private static readonly FrozenDictionary<string, ExprFunction> ExprFunctions =
        Enum.GetValues<ExprFunction>().ToFrozenDictionary(static f => f.ToString(), static f => f, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ValueTypes =
        new[] { "Text", "Whole", "Real", "Bool", "DateTime" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static ExprNode ParseExpression(JsonElement element)
    {
        var budget = new Budget();
        return ParseExpr(element, 0, ref budget);
    }

    public static void WriteExpression(Utf8JsonWriter writer, ExprNode node)
    {
        switch (node.Kind)
        {
            case ExprKind.Field:
                writer.WriteStartObject();
                writer.WriteString("field", node.Field);
                writer.WriteEndObject();
                break;
            case ExprKind.Value:
                writer.WriteStartObject();
                writer.WritePropertyName("value");
                if (node.Value is { ValueKind: not JsonValueKind.Undefined } value)
                {
                    value.WriteTo(writer);
                }
                else
                {
                    writer.WriteNullValue();
                }

                if (node.ValueType is { } type)
                {
                    writer.WriteString("type", type);
                }

                writer.WriteEndObject();
                break;
            case ExprKind.Call:
                writer.WriteStartObject();
                writer.WriteString("op", node.Function.ToString());
                writer.WriteStartArray("args");
                foreach (var arg in node.Args ?? [])
                {
                    WriteExpression(writer, arg);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                break;
            case ExprKind.Predicate:
                Write(writer, node.Predicate!);
                break;
        }
    }

    private static List<ExprNode> ParseArgs(JsonElement element, int depth, ref Budget budget)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new RequestShapeException("Filter 'args' must be an array of expressions such as {\"field\":\"price\"} or {\"value\":5}.");
        }

        var args = new List<ExprNode>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            args.Add(ParseExpr(item, depth, ref budget));
        }

        return args;
    }

    private static ExprNode ParseExpr(JsonElement element, int depth, ref Budget budget)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new RequestShapeException("Each expression must be an object: {\"field\":\"name\"}, {\"value\":5} or {\"op\":\"Mul\",\"args\":[...]}.");
        }

        string? field = null;
        string? op = null;
        string? type = null;
        JsonElement? value = null;
        JsonElement? args = null;
        var hasOther = false;
        foreach (var property in element.EnumerateObject())
        {
            if (Is(property.Name, "field"))
            {
                field = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : throw new RequestShapeException("Expression 'field' must be a string.");
            }
            else if (Is(property.Name, "value"))
            {
                value = property.Value.Clone();
            }
            else if (Is(property.Name, "type"))
            {
                type = property.Value.ValueKind == JsonValueKind.String && ValueTypes.Contains(property.Value.GetString()!)
                    ? CanonicalType(property.Value.GetString()!)
                    : throw new RequestShapeException("Expression 'type' must be one of Text, Whole, Real, Bool, DateTime.");
            }
            else if (Is(property.Name, "op"))
            {
                op = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()?.Trim()
                    : throw new RequestShapeException("Expression 'op' must be a string.");
            }
            else if (Is(property.Name, "args"))
            {
                args = property.Value;
            }
            else if (Is(property.Name, "rel"))
            {
                throw new RequestShapeException("Expression 'rel' (fields of a related document) is not available yet.");
            }
            else
            {
                hasOther = true;
            }
        }

        if (op is not null && ExprFunctions.TryGetValue(op, out var function))
        {
            if (field is not null || value is not null || type is not null || hasOther)
            {
                throw new RequestShapeException($"Expression '{function}' takes only 'op' and 'args'.");
            }

            budget.Enter(depth);
            var parsed = args is { } list ? ParseArgs(list, depth + 1, ref budget) : [];
            return ExprNode.Call(function, parsed);
        }

        if (op is not null)
        {
            return ExprNode.Condition(ParseNode(element, depth, ref budget));
        }

        if (hasOther || args is not null)
        {
            throw new RequestShapeException("An expression takes 'field', 'value' (with optional 'type'), or 'op' with 'args'.");
        }

        if (field is not null)
        {
            if (value is not null || type is not null)
            {
                throw new RequestShapeException("An expression is either {\"field\":...} or {\"value\":...}, not both.");
            }

            budget.Enter(depth);
            return ExprNode.FieldRef(field);
        }

        if (value is { } literal)
        {
            budget.Enter(depth);
            return ExprNode.Literal(literal, type);
        }

        throw new RequestShapeException("An expression needs 'field', 'value' or 'op'.");
    }

    private static string CanonicalType(string type)
    {
        foreach (var name in ValueTypes)
        {
            if (string.Equals(name, type, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return type;
    }
}
