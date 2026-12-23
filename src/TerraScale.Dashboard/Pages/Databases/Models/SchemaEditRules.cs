using TerraScale.Dashboard.Runtime;
using System.Globalization;
using System.Text.Json;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record SchemaProblem(string Target, string Message);

public static class SchemaEditRules
{
    public static readonly IReadOnlyList<string> SystemFields = ["id", "createdAt", "updatedAt"];

    public static FieldType? Type(string raw) =>
        Enum.TryParse<FieldType>(raw, ignoreCase: false, out var type) && Enum.IsDefined(type) ? type : null;

    public static string? NameProblem(string name) => name switch
    {
        { Length: 0 } => "Give the field a name, for example full_name.",
        "id" => "id is the document ID and is always there. Choose another name.",
        "createdAt" or "updatedAt" => $"{name} is set by TerraScale on every document. Choose another name.",
        { Length: > 63 } => "Use 63 characters or fewer.",
        _ when name[0] is >= 'A' and <= 'Z' || name.Any(static c => c is >= 'A' and <= 'Z') => $"Use lowercase letters, for example {name.ToLowerInvariant()}.",
        _ when !SchemaForms.IsName(name) => "Start with a letter and use only lowercase letters, digits and _ (for example full_name).",
        _ => null,
    };

    public static IReadOnlyList<SchemaProblem> Check(
        SchemaEditField row,
        int index,
        bool existingCollection,
        IReadOnlyCollection<string> collections,
        out FieldDefinition? parsed,
        FieldDefinition? saved = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(collections);
        parsed = null;
        var problems = new List<SchemaProblem>();
        string Id(string part) => SchemaEditForm.F(index, part);
        if (NameProblem(row.Name) is { } nameProblem)
        {
            problems.Add(new SchemaProblem(Id("n"), nameProblem));
        }

        if (Type(row.Type) is not { } type)
        {
            problems.Add(new SchemaProblem(Id("t"), "Choose a type."));
            return problems;
        }

        var numeric = type is FieldType.Whole or FieldType.Real;
        var text = type == FieldType.Text;
        double? min = null;
        double? max = null;
        if (numeric)
        {
            min = Real(row.Min, Id("lo"), "Minimum", problems);
            max = Real(row.Max, Id("hi"), "Maximum", problems);
            if (min is { } low && max is { } high && low > high)
            {
                problems.Add(new SchemaProblem(Id("hi"), $"Maximum {Show(high)} is below the minimum {Show(low)}. Raise it or lower the minimum."));
            }
        }

        int? minLength = null;
        int? maxLength = null;
        IReadOnlyList<string>? allowed = null;
        if (text)
        {
            minLength = Length(row.MinLength, Id("ln"), "Minimum length", problems);
            maxLength = Length(row.MaxLength, Id("lx"), "Maximum length", problems);
            if (minLength is { } shortest && maxLength is { } longest && shortest > longest)
            {
                problems.Add(new SchemaProblem(Id("lx"), $"Maximum length {longest} is below the minimum length {shortest}."));
            }

            var values = SchemaForms.List(row.Allowed);
            if (values.Count > 0)
            {
                allowed = [.. values.Distinct(StringComparer.Ordinal)];
            }
        }

        var reference = type == FieldType.Ref;
        if (reference && row.RefCollection.Length == 0)
        {
            problems.Add(new SchemaProblem(Id("rc"), "Choose the collection this field points to."));
        }
        else if (reference && !collections.Contains(row.RefCollection))
        {
            problems.Add(new SchemaProblem(Id("rc"), $"There is no collection named {row.RefCollection}. Create it first or pick another."));
        }

        var onDelete = Enum.TryParse<OnDeleteAction>(row.OnDelete, ignoreCase: false, out var action) && Enum.IsDefined(action) ? action : OnDeleteAction.Restrict;
        var defaultValue = row.Default;
        if (reference && defaultValue.Length > 0)
        {
            problems.Add(new SchemaProblem(Id("d"), "Reference fields can't have a default. Clear it."));
        }
        else if (defaultValue.Length > 0 && DefaultProblem(type, defaultValue, min, max, minLength, maxLength, allowed) is { } defaultProblem)
        {
            problems.Add(new SchemaProblem(Id("d"), defaultProblem));
        }

        if (existingCollection && row.Required && reference)
        {
            problems.Add(new SchemaProblem(Id("r"), "A reference field added to a collection that already exists must be optional. Untick Required."));
        }
        else if (existingCollection && row.Required && defaultValue.Length == 0)
        {
            problems.Add(new SchemaProblem(Id("d"), DefaultNeeded(row, saved)));
        }

        if (row.Searchable && !text)
        {
            problems.Add(new SchemaProblem(Id("s"), "Only text fields can be searchable."));
        }

        if (problems.Count > 0)
        {
            return problems;
        }

        parsed = new FieldDefinition(
            row.Name,
            type,
            row.Required,
            row.Unique,
            reference ? row.RefCollection : null,
            reference ? onDelete : OnDeleteAction.Restrict,
            defaultValue.Length > 0 && !reference ? defaultValue : null,
            text && row.Searchable,
            min,
            max,
            minLength,
            maxLength,
            allowed);
        return problems;
    }

    private static string DefaultNeeded(SchemaEditField row, FieldDefinition? saved)
    {
        const string Fix = "Enter one, or untick Required.";
        if (saved is null)
        {
            return $"Required fields need a default here, so documents that already exist get a value. {Fix}";
        }

        if (!string.Equals(saved.Name, row.Name, StringComparison.Ordinal))
        {
            return $"Renaming clears the saved {saved.Name} values, so a required field needs a default for documents that already exist. {Fix}";
        }

        if (!saved.Required)
        {
            return $"Making {row.Name} required means documents that already exist need a value, so enter a default here. {Fix}";
        }

        var cause = !saved.Unique && row.Unique ? $"Making {row.Name} unique"
            : !string.Equals(saved.Type.ToString(), row.Type, StringComparison.Ordinal) ? $"Changing the type of {row.Name}"
            : $"Changing {row.Name}";
        return $"{cause} removes it and adds it again, so documents that already exist need a default. {Fix}";
    }

    public static bool Same(FieldDefinition left, FieldDefinition right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return Normal(left) == Normal(right)
            && (left.AllowedValues ?? []).SequenceEqual(right.AllowedValues ?? [], StringComparer.Ordinal);
    }

    private static FieldDefinition Normal(FieldDefinition field) => field with
    {
        AllowedValues = null,
        RefCollection = field.Type == FieldType.Ref ? field.RefCollection : null,
        OnDelete = field.Type == FieldType.Ref ? field.OnDelete : OnDeleteAction.Restrict,
        DefaultValue = field.DefaultValue is { Length: > 0 } value ? value : null,
    };

    public static IReadOnlyList<string> Differences(FieldDefinition before, FieldDefinition after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var lines = new List<string>();
        if (!string.Equals(before.Name, after.Name, StringComparison.Ordinal))
        {
            lines.Add($"Name {before.Name} → {after.Name}");
        }

        if (before.Type != after.Type)
        {
            lines.Add($"Type {SchemaEditText.TypeName(before.Type)} → {SchemaEditText.TypeName(after.Type)}");
        }

        if (before.Required != after.Required)
        {
            lines.Add(after.Required ? "Now required" : "No longer required");
        }

        if (before.Unique != after.Unique)
        {
            lines.Add(after.Unique ? "Now unique" : "No longer unique");
        }

        if (before.Searchable != after.Searchable)
        {
            lines.Add(after.Searchable ? "Now searchable" : "No longer searchable");
        }

        if (!string.Equals(before.DefaultValue ?? string.Empty, after.DefaultValue ?? string.Empty, StringComparison.Ordinal))
        {
            lines.Add($"Default {SchemaEditText.Value(before.DefaultValue)} → {SchemaEditText.Value(after.DefaultValue)}");
        }

        var rulesBefore = SchemaEditText.Rules(before);
        var rulesAfter = SchemaEditText.Rules(after);
        if (!string.Equals(rulesBefore, rulesAfter, StringComparison.Ordinal))
        {
            lines.Add($"Rules {(rulesBefore.Length > 0 ? rulesBefore : "none")} → {(rulesAfter.Length > 0 ? rulesAfter : "none")}");
        }

        if (!string.Equals(before.RefCollection ?? string.Empty, after.RefCollection ?? string.Empty, StringComparison.Ordinal) || before.OnDelete != after.OnDelete)
        {
            lines.Add($"Points to {after.RefCollection} ({SchemaEditText.OnDelete(after.OnDelete)})");
        }

        return lines;
    }

    private static string? DefaultProblem(FieldType type, string value, double? min, double? max, int? minLength, int? maxLength, IReadOnlyList<string>? allowed)
    {
        switch (type)
        {
            case FieldType.Whole when !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _):
                return $"{value} is not a whole number. Use a value such as 0 or 42.";
            case FieldType.Real when !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) || !double.IsFinite(real):
                return $"{value} is not a number. Use a value such as 0 or 9.5 with a dot for decimals.";
            case FieldType.Bool when value is not ("true" or "false"):
                return "Use true or false.";
            case FieldType.DateTime when !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _):
                return $"{value} is not a date and time. Use ISO 8601, for example 2026-01-01T00:00:00Z.";
            case FieldType.Json when !IsJson(value):
                return "This is not valid JSON. Check quotes and brackets, for example {\"plan\": \"free\"}.";
            case FieldType.Text when allowed is { Count: > 0 } && !allowed.Contains(value, StringComparer.Ordinal):
                return $"{value} is not one of the allowed values ({string.Join(", ", allowed)}).";
            case FieldType.Text when minLength is { } shortest && value.Length < shortest:
                return $"The default is shorter than the minimum length {shortest}.";
            case FieldType.Text when maxLength is { } longest && value.Length > longest:
                return $"The default is longer than the maximum length {longest}.";
            case FieldType.Whole or FieldType.Real:
                var number = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (min is { } low && number < low)
                {
                    return $"The default {value} is below the minimum {Show(low)}.";
                }

                if (max is { } high && number > high)
                {
                    return $"The default {value} is above the maximum {Show(high)}.";
                }

                return null;
            default:
                return null;
        }
    }

    private static bool IsJson(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static double? Real(string raw, string target, string label, List<SchemaProblem> problems)
    {
        if (raw.Length == 0)
        {
            return null;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
        {
            return value;
        }

        problems.Add(new SchemaProblem(target, $"{label} must be a number such as 0 or 9.5."));
        return null;
    }

    private static int? Length(string raw, string target, string label, List<SchemaProblem> problems)
    {
        if (raw.Length == 0)
        {
            return null;
        }

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        problems.Add(new SchemaProblem(target, $"{label} must be a whole number of 0 or more."));
        return null;
    }

    private static string Show(double value) => value.ToString(CultureInfo.InvariantCulture);
}
