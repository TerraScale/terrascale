namespace TerraScale;

public static class Expr
{
    private const int MaxArgs = 32;

    public static ExprNode Field(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return ExprNode.FieldRef(field);
    }

    public static ExprNode Value(FilterValue value) => ExprNode.Literal(value, null);

    public static ExprNode Value(FilterValue value, ExprValueType type) => ExprNode.Literal(value, type);

    public static ExprNode Condition(FilterNode condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return ExprNode.Predicate(condition);
    }

    public static ExprNode Call(ExprFunction function, params ReadOnlySpan<ExprNode> args)
    {
        foreach (var arg in args)
        {
            ArgumentNullException.ThrowIfNull(arg, nameof(args));
        }
        return ExprNode.Call(function, args.ToArray());
    }

    public static ExprNode Add(params ReadOnlySpan<ExprNode> args) => Many(ExprFunction.Add, args);

    public static ExprNode Sub(ExprNode left, ExprNode right) => Call(ExprFunction.Sub, left, right);

    public static ExprNode Mul(params ReadOnlySpan<ExprNode> args) => Many(ExprFunction.Mul, args);

    public static ExprNode Div(ExprNode left, ExprNode right) => Call(ExprFunction.Div, left, right);

    public static ExprNode IntDiv(ExprNode left, ExprNode right) => Call(ExprFunction.IntDiv, left, right);

    public static ExprNode Mod(ExprNode left, ExprNode right) => Call(ExprFunction.Mod, left, right);

    public static ExprNode Neg(ExprNode value) => Call(ExprFunction.Neg, value);

    public static ExprNode Abs(ExprNode value) => Call(ExprFunction.Abs, value);

    public static ExprNode Round(ExprNode value) => Call(ExprFunction.Round, value);

    public static ExprNode Round(ExprNode value, int digits)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(digits);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(digits, 15);
        return Call(ExprFunction.Round, value, Value(digits));
    }

    public static ExprNode Floor(ExprNode value) => Call(ExprFunction.Floor, value);

    public static ExprNode Ceil(ExprNode value) => Call(ExprFunction.Ceil, value);

    public static ExprNode Least(params ReadOnlySpan<ExprNode> args) => Many(ExprFunction.Least, args);

    public static ExprNode Greatest(params ReadOnlySpan<ExprNode> args) => Many(ExprFunction.Greatest, args);

    public static ExprNode If(ExprNode condition, ExprNode then, ExprNode otherwise) =>
        Call(ExprFunction.If, condition, then, otherwise);

    public static ExprNode Coalesce(params ReadOnlySpan<ExprNode> args) => Many(ExprFunction.Coalesce, args);

    public static ExprNode Concat(params ReadOnlySpan<ExprNode> args) => Many(ExprFunction.Concat, args);

    public static ExprNode Length(ExprNode text) => Call(ExprFunction.Length, text);

    public static ExprNode Substring(ExprNode text, ExprNode start) => Call(ExprFunction.Substring, text, start);

    public static ExprNode Substring(ExprNode text, ExprNode start, ExprNode length) =>
        Call(ExprFunction.Substring, text, start, length);

    public static ExprNode Trim(ExprNode text) => Call(ExprFunction.Trim, text);

    public static ExprNode Year(ExprNode dateTime, string? zone = null) => Part(ExprFunction.Year, dateTime, zone);

    public static ExprNode Month(ExprNode dateTime, string? zone = null) => Part(ExprFunction.Month, dateTime, zone);

    public static ExprNode Day(ExprNode dateTime, string? zone = null) => Part(ExprFunction.Day, dateTime, zone);

    public static ExprNode Hour(ExprNode dateTime, string? zone = null) => Part(ExprFunction.Hour, dateTime, zone);

    public static ExprNode Minute(ExprNode dateTime, string? zone = null) => Part(ExprFunction.Minute, dateTime, zone);

    public static ExprNode Weekday(ExprNode dateTime, string? zone = null) => Part(ExprFunction.Weekday, dateTime, zone);

    public static ExprNode DateTrunc(ExprNode dateTime, ExprTimeUnit unit, string? zone = null)
    {
        if (unit == ExprTimeUnit.Second)
        {
            throw new ArgumentOutOfRangeException(nameof(unit), unit, "DateTrunc takes year, month, week, day, hour or minute.");
        }
        return zone is null
            ? Call(ExprFunction.DateTrunc, dateTime, Unit(unit))
            : Call(ExprFunction.DateTrunc, dateTime, Unit(unit), Zone(zone));
    }

    public static ExprNode DateAdd(ExprNode dateTime, ExprNode amount, ExprTimeUnit unit) =>
        Call(ExprFunction.DateAdd, dateTime, amount, Unit(unit));

    public static ExprNode DateDiff(ExprNode from, ExprNode to, ExprTimeUnit unit) =>
        Call(ExprFunction.DateDiff, from, to, Unit(unit));

    public static ExprNode Now() => Call(ExprFunction.Now);

    public static ExprNode Size(ExprNode value) => Call(ExprFunction.Size, value);

    public static ExprNode TypeOf(ExprNode value) => Call(ExprFunction.TypeOf, value);

    private static ExprNode Many(ExprFunction function, ReadOnlySpan<ExprNode> args)
    {
        if (args.Length is < 2 or > MaxArgs)
        {
            throw new ArgumentException($"{ExprNodeJsonConverter.FunctionName(function)} takes 2 to {MaxArgs} arguments.", nameof(args));
        }
        return Call(function, args);
    }

    private static ExprNode Part(ExprFunction function, ExprNode dateTime, string? zone) =>
        zone is null ? Call(function, dateTime) : Call(function, dateTime, Zone(zone));

    private static ExprNode Zone(string zone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zone);
        return Value(zone);
    }

    private static ExprNode Unit(ExprTimeUnit unit) => Value(unit switch
    {
        ExprTimeUnit.Second => "second",
        ExprTimeUnit.Minute => "minute",
        ExprTimeUnit.Hour => "hour",
        ExprTimeUnit.Day => "day",
        ExprTimeUnit.Week => "week",
        ExprTimeUnit.Month => "month",
        ExprTimeUnit.Year => "year",
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Unknown time unit."),
    });
}
