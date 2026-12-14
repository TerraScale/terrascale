using System.Globalization;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class SchemaVersionText
{
    private static readonly Dictionary<FieldType, string> TypeNames = new()
    {
        [FieldType.Text] = "Text",
        [FieldType.Whole] = "Whole",
        [FieldType.Real] = "Real",
        [FieldType.Bool] = "Bool",
        [FieldType.DateTime] = "DateTime",
        [FieldType.Json] = "JSON",
        [FieldType.Ref] = "Ref",
    };

    private static readonly Dictionary<FieldType, string> TypeHints = new()
    {
        [FieldType.Text] = "Text · strings",
        [FieldType.Whole] = "Whole · integers",
        [FieldType.Real] = "Real · decimals",
        [FieldType.Bool] = "Bool · true or false",
        [FieldType.DateTime] = "DateTime · ISO 8601",
        [FieldType.Json] = "JSON · nested data",
        [FieldType.Ref] = "Ref · local reference",
    };

    private static readonly Dictionary<CollectionMode, string> ModeHints = new()
    {
        [CollectionMode.Schema] = "Schema · strict, only declared fields",
        [CollectionMode.Hybrid] = "Hybrid · declared fields plus free properties",
        [CollectionMode.Schemaless] = "Schemaless · no typed fields",
    };

    public static IReadOnlyList<FieldType> Types { get; } = [.. TypeNames.Keys];

    public static IReadOnlyList<CollectionMode> Modes { get; } = [CollectionMode.Schema, CollectionMode.Hybrid, CollectionMode.Schemaless];

    public static IReadOnlyList<OnDeleteAction> DeleteActions { get; } = [OnDeleteAction.Restrict, OnDeleteAction.Cascade, OnDeleteAction.SetNull];

    public static string Type(FieldType type) => TypeNames.TryGetValue(type, out var name) ? name : type.ToString();

    public static string TypeHint(FieldType type) => TypeHints.TryGetValue(type, out var hint) ? hint : type.ToString();

    public static string ModeHint(CollectionMode mode) => ModeHints.TryGetValue(mode, out var hint) ? hint : mode.ToString();

    public static string Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;

    public static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Constraints(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var parts = new List<string>();
        if (field.Min is not null || field.Max is not null)
        {
            parts.Add($"{Number(field.Min)}…{Number(field.Max)}");
        }

        if (field.MinLength is not null || field.MaxLength is not null)
        {
            parts.Add($"len {Number(field.MinLength)}…{Number(field.MaxLength)}");
        }

        if (field.AllowedValues is { Count: > 0 } allowed)
        {
            parts.Add(allowed.Count <= 4 ? string.Join(" | ", allowed) : $"{string.Join(" | ", allowed.Take(3))} | +{Count(allowed.Count - 3)}");
        }

        if (field.DefaultValue is { Length: > 0 } fallback)
        {
            parts.Add($"= {fallback}");
        }

        return string.Join(" · ", parts);
    }

    public static string DatabaseLabel(DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Tenant is { } tenant ? $"{tenant.Name} · {tenant.Environment} · {tenant.Service}" : database.Name;
    }

    public static string Summary(IReadOnlyList<CreateCollectionRequest> collections)
    {
        ArgumentNullException.ThrowIfNull(collections);
        var fields = collections.Sum(static collection => collection.Fields?.Count ?? 0);
        var indexes = collections.Sum(static collection => collection.Indexes?.Count ?? 0);
        var relations = collections.Sum(static collection => collection.Relations?.Count ?? 0);
        return string.Join(" · ",
            Quantity(collections.Count, "collection", "collections"),
            Quantity(fields, "field", "fields"),
            Quantity(indexes, "index", "indexes"),
            Quantity(relations, "relation", "relations"));
    }

    private static string Quantity(int value, string singular, string plural) => $"{Count(value)} {(value == 1 ? singular : plural)}";

    public static string Published(DateTimeOffset at) => at.ToUniversalTime().ToString("MMM d, yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
