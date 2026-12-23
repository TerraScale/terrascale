using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

[JsonConverter(typeof(StrictEnumConverter<ExprFunction>))]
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

public enum ExprKind
{
    Field,
    Value,
    Call,
    Predicate,
}

[JsonConverter(typeof(ExprNodeJsonConverter))]
public sealed record ExprNode(
    ExprKind Kind,
    string? Field = null,
    JsonElement? Value = null,
    string? ValueType = null,
    ExprFunction Function = ExprFunction.Add,
    IReadOnlyList<ExprNode>? Args = null,
    FilterNode? Predicate = null)
{
    public static ExprNode FieldRef(string field) => new(ExprKind.Field, Field: field);

    public static ExprNode Literal(JsonElement value, string? type = null) => new(ExprKind.Value, Value: value, ValueType: type);

    public static ExprNode Call(ExprFunction function, params IReadOnlyList<ExprNode> args) => new(ExprKind.Call, Function: function, Args: args);

    public static ExprNode Condition(FilterNode predicate) => new(ExprKind.Predicate, Predicate: predicate);
}

public sealed record ComputedField(string As, ExprNode Expr);

public sealed class ExprNodeJsonConverter : JsonConverter<ExprNode>
{
    public override ExprNode? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("An expression must be a JSON object.");
        }

        using var document = JsonDocument.ParseValue(ref reader);
        return FilterJson.ParseExpression(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, ExprNode value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        FilterJson.WriteExpression(writer, value);
    }
}

public sealed class RequestShapeException(string message) : JsonException(message);
