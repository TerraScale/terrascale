using TerraScale.Dashboard.Runtime;
using System.Globalization;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record SchemaTypeChoice(FieldType Type, string Label, string Hint);

public static class SchemaEditText
{
    public static IReadOnlyList<SchemaTypeChoice> Types { get; } =
    [
        new(FieldType.Text, "Text", "Names, emails, labels"),
        new(FieldType.Whole, "Whole number", "Counts, quantities, ages"),
        new(FieldType.Real, "Decimal number", "Prices, ratings, scores"),
        new(FieldType.Bool, "Yes or no", "Flags such as active"),
        new(FieldType.DateTime, "Date and time", "ISO 8601 in UTC"),
        new(FieldType.Json, "JSON", "Nested objects and lists"),
        new(FieldType.Ref, "Reference", "A document in another collection"),
    ];

    public static string TypeName(FieldType type) => Types.FirstOrDefault(choice => choice.Type == type)?.Label ?? type.ToString();

    public static string TypeName(string raw) => SchemaEditRules.Type(raw) is { } type ? TypeName(type) : raw;

    public static string Mode(CollectionMode mode) => mode switch
    {
        CollectionMode.Schemaless => "Schemaless",
        CollectionMode.Hybrid => "Hybrid",
        CollectionMode.Schema => "Schema",
        _ => mode.ToString(),
    };

    public const string SchemalessLater = "Good for logs and events. Fields can't be added later, so choose Hybrid if you may want typed fields.";

    public static string ModeHint(CollectionMode mode) => mode switch
    {
        CollectionMode.Schemaless => "Accepts any JSON document without declared fields.",
        CollectionMode.Hybrid => "Checks the fields below and accepts any other keys too.",
        CollectionMode.Schema => "Accepts only the fields below and checks every one.",
        _ => string.Empty,
    };

    public static string OnDelete(OnDeleteAction action) => action switch
    {
        OnDeleteAction.Restrict => "block deleting the target",
        OnDeleteAction.Cascade => "delete this document too",
        OnDeleteAction.SetNull => "clear this field",
        _ => action.ToString(),
    };

    public static string OnDeleteLabel(OnDeleteAction action) => action switch
    {
        OnDeleteAction.Restrict => "Block the delete",
        OnDeleteAction.Cascade => "Delete this document too",
        OnDeleteAction.SetNull => "Clear this field",
        _ => action.ToString(),
    };

    public static string Value(string? value) => value is { Length: > 0 } text ? text : "none";

    public static string Rules(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var parts = new List<string>();
        if (field.Min is { } min && field.Max is { } max)
        {
            parts.Add($"{Number(min)} to {Number(max)}");
        }
        else if (field.Min is { } low)
        {
            parts.Add($"at least {Number(low)}");
        }
        else if (field.Max is { } high)
        {
            parts.Add($"at most {Number(high)}");
        }

        if (field.MinLength is { } shortest && field.MaxLength is { } longest)
        {
            parts.Add(shortest == longest ? $"exactly {Count(shortest)} characters" : $"{Count(shortest)} to {Count(longest)} characters");
        }
        else if (field.MinLength is { } atLeast)
        {
            parts.Add($"at least {Count(atLeast)} characters");
        }
        else if (field.MaxLength is { } atMost)
        {
            parts.Add($"up to {Count(atMost)} characters");
        }

        if (field.AllowedValues is { Count: > 0 } allowed)
        {
            parts.Add($"one of {string.Join(", ", allowed)}");
        }

        return string.Join("; ", parts);
    }

    public static string RawRules(SchemaEditField row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var type = SchemaEditRules.Type(row.Type);
        var parts = new List<string>();
        if (type is FieldType.Whole or FieldType.Real)
        {
            parts.Add((row.Min, row.Max) switch
            {
                ({ Length: > 0 } low, { Length: > 0 } high) => $"{low} to {high}",
                ({ Length: > 0 } low, _) => $"at least {low}",
                (_, { Length: > 0 } high) => $"at most {high}",
                _ => string.Empty,
            });
        }

        if (type == FieldType.Text)
        {
            parts.Add((row.MinLength, row.MaxLength) switch
            {
                ({ Length: > 0 } low, { Length: > 0 } high) when low == high => $"exactly {low} characters",
                ({ Length: > 0 } low, { Length: > 0 } high) => $"{low} to {high} characters",
                ({ Length: > 0 } low, _) => $"at least {low} characters",
                (_, { Length: > 0 } high) => $"up to {high} characters",
                _ => string.Empty,
            });
            if (SchemaForms.List(row.Allowed) is { Count: > 0 } allowed)
            {
                parts.Add($"one of {string.Join(", ", allowed)}");
            }
        }

        return string.Join("; ", parts.Where(static part => part.Length > 0));
    }

    public static string ProblemLabel(SchemaEdit edit, string target)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(target);
        var digits = new string([.. target.Skip(1).TakeWhile(char.IsAsciiDigit)]);
        if (target.Length == 0 || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var row))
        {
            return "the field";
        }

        return target[0] switch
        {
            'f' when row < edit.Fields.Count => Named(edit.Fields[row].Name, edit.Fields[row].Origin, $"new field {row + 1}"),
            'x' when row < edit.Indexes.Count => $"index {Named(edit.Indexes[row].Name, edit.Indexes[row].Origin, $"{row + 1}")}",
            'r' when row < edit.Relations.Count => $"relation {Named(edit.Relations[row].Name, edit.Relations[row].Origin, $"{row + 1}")}",
            _ => "the field",
        };
    }

    public static string ProblemNotice(SchemaEdit edit, IReadOnlyList<SchemaProblem> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);
        var first = ProblemLabel(edit, problems.Count > 0 ? problems[0].Target : string.Empty);
        return problems.Count == 1
            ? $"Fix the problem at {first}, then review again."
            : $"Fix the {problems.Count} problems marked below, starting at {first}, then review again.";
    }

    private static string Named(string name, string origin, string fallback) => name.Length > 0 ? name : origin.Length > 0 ? origin : fallback;

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Plural(long value, string one, string many) => value == 1 ? $"1 {one}" : $"{Count(value)} {many}";

    private static string Number(double value) => value.ToString(CultureInfo.InvariantCulture);
}
