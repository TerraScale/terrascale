using System.Text.Json;

namespace TerraScale.Sdk;

public readonly record struct FilterValue(JsonElement Element)
{
    public static FilterValue Null { get; } = new(JsonElement.Parse("null"));

    public static implicit operator FilterValue(string? value) =>
        value is null ? Null : new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(int value) => new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(long value) => new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(double value) => new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(decimal value) => new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(bool value) => new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(DateTimeOffset value) =>
        new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(Guid value) => new(JsonSerializer.SerializeToElement(value, SdkJson.Options));

    public static implicit operator FilterValue(JsonElement value) => new(value);
}

public static class Filter
{
    private static readonly JsonElement s_false = JsonElement.Parse("false");

    public static FilterNode Eq(string field, FilterValue value) => Compare(FilterOperator.Eq, field, value);

    public static FilterNode Neq(string field, FilterValue value) => Compare(FilterOperator.Neq, field, value);

    public static FilterNode Gt(string field, FilterValue value) => Compare(FilterOperator.Gt, field, value);

    public static FilterNode Gte(string field, FilterValue value) => Compare(FilterOperator.Gte, field, value);

    public static FilterNode Lt(string field, FilterValue value) => Compare(FilterOperator.Lt, field, value);

    public static FilterNode Lte(string field, FilterValue value) => Compare(FilterOperator.Lte, field, value);

    public static FilterNode Contains(string field, string text) => Compare(FilterOperator.Contains, field, text);

    public static FilterNode StartsWith(string field, string text) => Compare(FilterOperator.StartsWith, field, text);

    public static FilterNode EndsWith(string field, string text) => Compare(FilterOperator.EndsWith, field, text);

    public static FilterNode In(string field, params ReadOnlySpan<FilterValue> values)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        var elements = new JsonElement[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            elements[i] = values[i].Element;
        }
        return new FilterNode(
            FilterOperator.In,
            field,
            JsonSerializer.SerializeToElement<IReadOnlyList<JsonElement>>(elements, SdkJson.Options));
    }

    public static FilterNode NotIn(string field, params ReadOnlySpan<FilterValue> values)
    {
        var node = In(field, values);
        return node with { Op = FilterOperator.NotIn };
    }

    public static FilterNode IContains(string field, string text) => Compare(FilterOperator.IContains, field, text);

    public static FilterNode ArrayContains(string field, FilterValue value) => Compare(FilterOperator.ArrayContains, field, value);

    public static FilterNode Exists(string field, bool exists = true) => Compare(FilterOperator.Exists, field, exists);

    public static FilterNode IsNull(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.IsNull, field);
    }

    public static FilterNode IsNotNull(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.IsNull, field, s_false);
    }

    public static FilterNode And(params ReadOnlySpan<FilterNode> filters) => Group(FilterOperator.And, filters);

    public static FilterNode Or(params ReadOnlySpan<FilterNode> filters) => Group(FilterOperator.Or, filters);

    public static FilterNode Not(FilterNode filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return new FilterNode(FilterOperator.Not, Children: [filter]);
    }

    public static FilterNode Relation(string relation, FilterNode? filter = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(relation);
        return new FilterNode(FilterOperator.Relation, RelationName: relation, RelationFilter: filter);
    }

    internal static FilterNode Combine(FilterOperator op, FilterNode? current, FilterNode next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (current is null)
        {
            return next;
        }
        return current.Op == op && current.Children is { } children
            ? current with { Children = [.. children, next] }
            : new FilterNode(op, Children: [current, next]);
    }

    private static FilterNode Compare(FilterOperator op, string field, FilterValue value)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(op, field, value.Element);
    }

    private static FilterNode Group(FilterOperator op, ReadOnlySpan<FilterNode> filters)
    {
        foreach (var filter in filters)
        {
            ArgumentNullException.ThrowIfNull(filter);
        }
        return new FilterNode(op, Children: [.. filters]);
    }
}
