using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

[JsonConverter(typeof(JsonStringEnumConverter<ExprFunction>))]
public enum ExprFunction
{
    Add,
    Sub,
    Mul,
    Div,
    IntDiv,
    Mod,
    Neg,
    Abs,
    Round,
    Floor,
    Ceil,
    Least,
    Greatest,
    If,
    Coalesce,
    Concat,
    Length,
    Substring,
    Trim,
    Year,
    Month,
    Day,
    Hour,
    Minute,
    Weekday,
    DateTrunc,
    DateAdd,
    DateDiff,
    Now,
    Size,
    TypeOf,
}

[JsonConverter(typeof(JsonStringEnumConverter<ExprValueType>))]
public enum ExprValueType
{
    Text,
    Whole,
    Real,
    Bool,
    DateTime,
}

public enum ExprTimeUnit
{
    Second,
    Minute,
    Hour,
    Day,
    Week,
    Month,
    Year,
}

public enum ExprKind
{
    Field,
    Value,
    Call,
    Condition,
}

[JsonConverter(typeof(ExprNodeJsonConverter))]
public sealed record ExprNode
{
    private ExprNode(
        ExprKind kind,
        string? field = null,
        FilterValue? value = null,
        ExprValueType? type = null,
        ExprFunction? function = null,
        IReadOnlyList<ExprNode>? args = null,
        FilterNode? condition = null)
    {
        Kind = kind;
        Field = field;
        Value = value;
        Type = type;
        Function = function;
        Args = args;
        Condition = condition;
    }

    public ExprKind Kind { get; }

    public string? Field { get; }

    public FilterValue? Value { get; }

    public ExprValueType? Type { get; }

    public ExprFunction? Function { get; }

    public IReadOnlyList<ExprNode>? Args { get; }

    public FilterNode? Condition { get; }

    public static implicit operator ExprNode(FilterNode condition) => Expr.Condition(condition);

    public static implicit operator ExprNode(long value) => Expr.Value(value);

    public static implicit operator ExprNode(double value) => Expr.Value(value);

    public static implicit operator ExprNode(decimal value) => Expr.Value(value);

    public static implicit operator ExprNode(bool value) => Expr.Value(value);

    public static implicit operator ExprNode(DateTimeOffset value) => Expr.Value(value, ExprValueType.DateTime);

    internal static ExprNode FieldRef(string field) => new(ExprKind.Field, field: field);

    internal static ExprNode Literal(FilterValue value, ExprValueType? type) => new(ExprKind.Value, value: value, type: type);

    internal static ExprNode Call(ExprFunction function, IReadOnlyList<ExprNode> args) =>
        new(ExprKind.Call, function: function, args: args);

    internal static ExprNode Predicate(FilterNode condition) => new(ExprKind.Condition, condition: condition);
}

public sealed record ComputedField(string As, ExprNode Expr);

public sealed record AggregateGroup
{
    private AggregateGroup(string? field, ComputedField? computed)
    {
        Field = field;
        Computed = computed;
    }

    public string? Field { get; }

    public ComputedField? Computed { get; }

    public static AggregateGroup ByField(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new AggregateGroup(field, null);
    }

    public static AggregateGroup ByExpr(string alias, ExprNode expression)
    {
        ArgumentException.ThrowIfNullOrEmpty(alias);
        ArgumentNullException.ThrowIfNull(expression);
        return new AggregateGroup(null, new ComputedField(alias, expression));
    }
}

public sealed class ExprNodeJsonConverter : JsonConverter<ExprNode>
{
    public override ExprNode? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        using var document = JsonDocument.ParseValue(ref reader);
        return Parse(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, ExprNode value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        WriteNode(writer, value);
    }

    internal static void WriteNode(Utf8JsonWriter writer, ExprNode node)
    {
        switch (node.Kind)
        {
            case ExprKind.Field:
                writer.WriteStartObject();
                writer.WriteString("field"u8, node.Field);
                writer.WriteEndObject();
                break;
            case ExprKind.Value:
                writer.WriteStartObject();
                writer.WritePropertyName("value"u8);
                (node.Value ?? FilterValue.Null).WriteTo(writer);
                if (node.Type is { } type)
                {
                    writer.WriteString("type"u8, TypeName(type));
                }
                writer.WriteEndObject();
                break;
            case ExprKind.Call:
                writer.WriteStartObject();
                writer.WriteString("op"u8, FunctionName(node.Function ?? ExprFunction.Add));
                writer.WriteStartArray("args"u8);
                foreach (var arg in node.Args ?? [])
                {
                    WriteNode(writer, arg);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                break;
            case ExprKind.Condition:
                JsonSerializer.Serialize(writer, node.Condition!, SdkWireJsonContext.Default.FilterNode);
                break;
            default:
                throw new JsonException("Unknown expression kind.");
        }
    }

    internal static string FunctionName(ExprFunction function) => function switch
    {
        ExprFunction.Add => "Add",
        ExprFunction.Sub => "Sub",
        ExprFunction.Mul => "Mul",
        ExprFunction.Div => "Div",
        ExprFunction.IntDiv => "IntDiv",
        ExprFunction.Mod => "Mod",
        ExprFunction.Neg => "Neg",
        ExprFunction.Abs => "Abs",
        ExprFunction.Round => "Round",
        ExprFunction.Floor => "Floor",
        ExprFunction.Ceil => "Ceil",
        ExprFunction.Least => "Least",
        ExprFunction.Greatest => "Greatest",
        ExprFunction.If => "If",
        ExprFunction.Coalesce => "Coalesce",
        ExprFunction.Concat => "Concat",
        ExprFunction.Length => "Length",
        ExprFunction.Substring => "Substring",
        ExprFunction.Trim => "Trim",
        ExprFunction.Year => "Year",
        ExprFunction.Month => "Month",
        ExprFunction.Day => "Day",
        ExprFunction.Hour => "Hour",
        ExprFunction.Minute => "Minute",
        ExprFunction.Weekday => "Weekday",
        ExprFunction.DateTrunc => "DateTrunc",
        ExprFunction.DateAdd => "DateAdd",
        ExprFunction.DateDiff => "DateDiff",
        ExprFunction.Now => "Now",
        ExprFunction.Size => "Size",
        ExprFunction.TypeOf => "TypeOf",
        _ => throw new ArgumentOutOfRangeException(nameof(function), function, "Unknown expression function."),
    };

    internal static string TypeName(ExprValueType type) => type switch
    {
        ExprValueType.Text => "Text",
        ExprValueType.Whole => "Whole",
        ExprValueType.Real => "Real",
        ExprValueType.Bool => "Bool",
        ExprValueType.DateTime => "DateTime",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown expression value type."),
    };

    private static ExprNode Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("An expression must be a JSON object.");
        }
        if (element.TryGetProperty("op"u8, out var op))
        {
            if (op.ValueKind == JsonValueKind.String
                && op.GetString() is { Length: > 0 } name
                && char.IsLetter(name[0])
                && Enum.TryParse<ExprFunction>(name, ignoreCase: true, out var function))
            {
                var args = new List<ExprNode>();
                if (element.TryGetProperty("args"u8, out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        args.Add(Parse(item));
                    }
                }
                return ExprNode.Call(function, args);
            }
            return ExprNode.Predicate(element.Deserialize(SdkWireJsonContext.Default.FilterNode)
                ?? throw new JsonException("An expression condition must be a filter object."));
        }
        if (element.TryGetProperty("field"u8, out var field) && field.ValueKind == JsonValueKind.String)
        {
            return ExprNode.FieldRef(field.GetString()!);
        }
        if (element.TryGetProperty("value"u8, out var value))
        {
            ExprValueType? type = element.TryGetProperty("type"u8, out var typeName)
                && typeName.ValueKind == JsonValueKind.String
                && Enum.TryParse<ExprValueType>(typeName.GetString(), ignoreCase: true, out var parsed)
                    ? parsed
                    : null;
            return ExprNode.Literal(new FilterValue(value.Clone()), type);
        }
        throw new JsonException("An expression needs 'field', 'value' or 'op'.");
    }
}
