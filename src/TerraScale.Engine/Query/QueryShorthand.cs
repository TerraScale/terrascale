namespace TerraScale.Engine.Query;

public readonly record struct QueryShorthandInvalid(string Message);

public readonly union SortShorthandOutcome(SortSpec, QueryShorthandInvalid);

public readonly union IncludeShorthandOutcome(IncludeSpec, QueryShorthandInvalid);

public static class QueryShorthand
{
    public static SortShorthandOutcome ParseSort(string? text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return new QueryShorthandInvalid("Sort entries must name a field, for example \"-createdAt\" or \"name\".");
        }

        var direction = trimmed[0] == '-' ? SortDirection.Desc : SortDirection.Asc;
        var field = trimmed[0] is '-' or '+' ? trimmed[1..] : trimmed;
        if (string.IsNullOrWhiteSpace(field) || field != field.Trim())
        {
            return new QueryShorthandInvalid($"Sort entry '{trimmed}' must name a field after its optional '-' or '+' prefix.");
        }

        return new SortSpec(field, direction);
    }

    public static IncludeShorthandOutcome ParseInclude(string? text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        return trimmed.Length == 0
            ? new QueryShorthandInvalid("Include entries must name a relation.")
            : new IncludeSpec(trimmed);
    }
}
