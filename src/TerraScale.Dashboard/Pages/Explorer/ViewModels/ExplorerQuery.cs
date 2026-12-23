using System.Globalization;
using TerraScale.Dashboard.Pages.Explorer.Models;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public sealed record ExplorerQuerySpec(FilterNode? Where, SortSpec Sort, IReadOnlyList<string> Include, int Limit, int Offset);

public static class ExplorerQuery
{
    public static ExplorerQuerySpec Spec(ExplorerState state, CollectionDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(state);
        var sort = state.Sort.StartsWith('-') ? new SortSpec(state.Sort[1..], SortDirection.Desc) : new SortSpec(state.Sort);
        return new ExplorerQuerySpec(FilterOf(state, definition), sort, state.Include, state.Limit, state.Offset);
    }

    public static DocumentQuery Apply(DocumentQuery query, ExplorerQuerySpec spec)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(spec);
        var configured = query.Limit(spec.Limit).Offset(spec.Offset);
        if (spec.Where is { } filter)
        {
            configured = configured.Where(filter);
        }

        foreach (var relation in spec.Include)
        {
            configured = configured.Include(relation);
        }

        return spec.Sort.Direction == SortDirection.Desc ? configured.SortByDesc(spec.Sort.Field) : configured.SortBy(spec.Sort.Field);
    }

    public static LiveQueryBuilder Apply(LiveQueryBuilder builder, ExplorerQuerySpec spec)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(spec);
        var configured = builder.Limit(spec.Limit).Total();
        if (spec.Where is { } filter)
        {
            configured = configured.Where(filter);
        }

        foreach (var relation in spec.Include)
        {
            configured = configured.Include(relation);
        }

        return spec.Sort.Direction == SortDirection.Desc ? configured.SortByDesc(spec.Sort.Field) : configured.SortBy(spec.Sort.Field);
    }

    public static CollectionExportOptions Export(ExplorerQuerySpec spec, CollectionExportFormat format, int limit)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new CollectionExportOptions { Format = format, Where = spec.Where, Sort = [spec.Sort], Limit = limit };
    }

    public static SearchRequest Search(ExplorerState state, ExplorerQuerySpec spec)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(spec);
        return new SearchRequest(
            state.Search,
            spec.Limit,
            spec.Offset,
            spec.Where,
            spec.Include.Count > 0 ? [.. spec.Include.Select(static relation => new IncludeSpec(relation))] : null);
    }

    public static FilterNode? FilterOf(ExplorerState state, CollectionDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.FilterField.Length == 0)
        {
            return null;
        }

        var field = state.FilterField;
        var text = state.FilterValue;
        if (state.IsFieldComparison)
        {
            return Filter.CompareFields(ComparisonOperator(state.FilterOp), field, text);
        }

        var type = field == "id" ? FieldType.Text
            : field is "createdAt" or "updatedAt" ? FieldType.DateTime
            : definition?.Fields.FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.Ordinal))?.Type;
        var op = state.FilterOp;
        return op == "neq" ? Filter.Neq(field, Value(text, type))
            : op == "gt" ? Filter.Gt(field, Value(text, type))
            : op == "gte" ? Filter.Gte(field, Value(text, type))
            : op == "lt" ? Filter.Lt(field, Value(text, type))
            : op == "lte" ? Filter.Lte(field, Value(text, type))
            : op == "in" ? Filter.In(field, Values(text, type))
            : op == "notIn" ? Filter.NotIn(field, Values(text, type))
            : op == "contains" ? Filter.Contains(field, text)
            : op == "iContains" ? Filter.IContains(field, text)
            : op == "startsWith" ? Filter.StartsWith(field, text)
            : op == "isNull" ? Filter.IsNull(field)
            : op == "isNotNull" ? Filter.IsNotNull(field)
            : Filter.Eq(field, Value(text, type));
    }

    private static FilterOperator ComparisonOperator(string op) => op switch
    {
        "neq" => FilterOperator.Neq,
        "gt" => FilterOperator.Gt,
        "gte" => FilterOperator.Gte,
        "lt" => FilterOperator.Lt,
        "lte" => FilterOperator.Lte,
        _ => FilterOperator.Eq,
    };

    public static string? ValidationProblem(ExplorerState state, CollectionDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.FilterField.Length == 0 || state.IsNullOp)
        {
            return null;
        }

        if (state.IsFieldComparison)
        {
            return state.FilterValue.Length == 0 ? "Choose the field to compare with." : null;
        }

        var op = state.FilterOp;
        if (op is "contains" or "iContains" or "startsWith")
        {
            return null;
        }

        var field = state.FilterField;
        var type = field == "id" ? FieldType.Text
            : field is "createdAt" or "updatedAt" ? FieldType.DateTime
            : definition?.Fields.FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.Ordinal))?.Type;
        if (type is null or FieldType.Text or FieldType.Ref or FieldType.Json)
        {
            return null;
        }

        string[] values = op is "in" or "notIn"
            ? state.FilterValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [state.FilterValue];
        if (values.Length == 0)
        {
            return $"Enter at least one value to filter '{field}'.";
        }

        var invalid = values.FirstOrDefault(value => !IsValidValue(value, type.Value));
        return invalid is null ? null : $"Filter value '{invalid}' is not a valid {ValueLabel(type.Value)} for field '{field}'.";
    }

    private static bool IsValidValue(string text, FieldType type) => type switch
    {
        FieldType.Bool => bool.TryParse(text, out _),
        FieldType.Whole => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        FieldType.Real => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number),
        FieldType.DateTime => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
        _ => true,
    };

    private static string ValueLabel(FieldType type) => type switch
    {
        FieldType.Bool => "true or false",
        FieldType.Whole => "a whole number",
        FieldType.Real => "a number",
        FieldType.DateTime => "a date and time",
        _ => "a value",
    };

    private static FilterValue[] Values(string text, FieldType? type) =>
        [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(value => Value(value, type))];

    private static FilterValue Value(string text, FieldType? type)
    {
        if (type is FieldType.Text or FieldType.Ref or FieldType.DateTime)
        {
            return text;
        }

        if (type is FieldType.Bool)
        {
            return bool.TryParse(text, out var flag) ? flag : text;
        }

        if (type is FieldType.Whole)
        {
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole) ? whole : text;
        }

        if (type is FieldType.Real)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : text;
        }

        return Guess(text);
    }

    private static FilterValue Guess(string text)
    {
        if (string.Equals(text, "null", StringComparison.Ordinal))
        {
            return FilterValue.Null;
        }

        if (bool.TryParse(text, out var flag))
        {
            return flag;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
        {
            return whole;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real)
            ? real
            : text;
    }
}
