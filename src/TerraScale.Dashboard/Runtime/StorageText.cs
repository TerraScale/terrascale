using System.Globalization;

namespace TerraScale.Dashboard.Runtime;

public static class StorageText
{
    public static IReadOnlyList<FieldType> FieldTypes { get; } = Enum.GetValues<FieldType>();

    public static IReadOnlyList<CollectionMode> Modes { get; } = [CollectionMode.Schemaless, CollectionMode.Hybrid, CollectionMode.Schema];

    public static IReadOnlyList<OnDeleteAction> DeleteActions { get; } = Enum.GetValues<OnDeleteAction>();

    public const string ActiveSize = "Documents, indexes and recent changes";

    public const string ColdSize = "Size before compression, in cold storage";

    public static string Tier(string tier) =>
        string.Equals(tier, StorageTiers.Cold, StringComparison.Ordinal) ? "Cold"
        : string.Equals(tier, StorageTiers.Hot, StringComparison.Ordinal) ? "Hot"
        : tier;

    public static string TierTone(string tier) =>
        string.Equals(tier, StorageTiers.Cold, StringComparison.Ordinal) ? DashboardTones.Info : DashboardTones.Ok;

    public static string Ratio(long raw, long compressed) =>
        raw > 0 && compressed > 0 ? string.Create(CultureInfo.InvariantCulture, $"{(double)raw / compressed:0.0}×") : "—";

    public static string ModeTone(CollectionMode mode) =>
        mode == CollectionMode.Schema ? DashboardTones.Accent
        : mode == CollectionMode.Hybrid ? DashboardTones.Info
        : DashboardTones.Muted;

    public static string ModeLabel(CollectionMode mode) =>
        mode == CollectionMode.Schema ? "Schema"
        : mode == CollectionMode.Hybrid ? "Hybrid"
        : "Schemaless";

    public static string Constraints(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var parts = new List<string>();
        if (field.Required)
        {
            parts.Add("required");
        }

        if (field.Unique)
        {
            parts.Add("unique");
        }

        if (field.Searchable)
        {
            parts.Add("searchable");
        }

        if (field.RefCollection is { Length: > 0 } target)
        {
            parts.Add($"→ {target} ({field.OnDelete.ToString().ToLowerInvariant()})");
        }

        if (field.Min is { } min)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"min {min}"));
        }

        if (field.Max is { } max)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"max {max}"));
        }

        if (field.MinLength is { } minLength)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"minLength {minLength}"));
        }

        if (field.MaxLength is { } maxLength)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"maxLength {maxLength}"));
        }

        if (field.AllowedValues is { Count: > 0 } allowed)
        {
            parts.Add($"one of {string.Join(", ", allowed)}");
        }

        if (field.DefaultValue is { Length: > 0 } fallback)
        {
            parts.Add($"default {fallback}");
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : "optional";
    }

    public static string ShortId(string id) => id.Length > 12 ? id[..12] : id;
}
