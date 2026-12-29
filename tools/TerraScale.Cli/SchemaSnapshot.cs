using System.Globalization;
using System.Text.Json;
using TerraScale;

namespace TerraScale.Cli;

internal sealed record SchemaChange(string Action, string Kind, string Collection, string? Name, string Detail);

internal readonly union SchemaCaptureOutcome(IReadOnlyList<CreateCollectionRequest>, ApiFailure);

internal readonly union SchemaOrderOutcome(IReadOnlyList<CreateCollectionRequest>, string);

internal static class SchemaSnapshot
{
    internal static async Task<SchemaCaptureOutcome> CaptureAsync(DatabaseClient database, CancellationToken ct) =>
        await database.ListCollectionsAsync(ct) switch
        {
            IReadOnlyList<CollectionDefinition> collections => Capture(collections),
            ApiFailure failure => failure,
        };

    internal static SchemaCaptureOutcome Capture(IReadOnlyList<CollectionDefinition> collections) =>
        new SchemaCaptureOutcome((IReadOnlyList<CreateCollectionRequest>)[.. collections
            .OrderBy(static collection => collection.Name, StringComparer.Ordinal)
            .Select(static collection => new CreateCollectionRequest(
                collection.Name,
                collection.Mode,
                collection.Fields.Count > 0 ? collection.Fields : null,
                collection.Indexes.Count > 0 ? collection.Indexes : null,
                collection.Relations.Count > 0 ? collection.Relations : null)
            {
                Description = collection.Description,
            })]);

    internal static SchemaOrderOutcome OrderForCreate(IReadOnlyList<CreateCollectionRequest> collections)
    {
        var pending = collections.ToDictionary(static collection => collection.Name, StringComparer.Ordinal);
        var ordered = new List<CreateCollectionRequest>(collections.Count);
        while (pending.Count > 0)
        {
            var ready = pending.Values
                .Where(collection => (collection.Fields ?? []).All(field =>
                    field.RefCollection is not { } target
                    || string.Equals(target, collection.Name, StringComparison.Ordinal)
                    || !pending.ContainsKey(target)))
                .OrderBy(static collection => collection.Name, StringComparer.Ordinal)
                .ToArray();
            if (ready.Length == 0)
            {
                return $"Collections {string.Join(", ", pending.Keys.Order(StringComparer.Ordinal).Select(static name => $"'{name}'"))} reference each other through ref fields, so they cannot be created in one pass.";
            }

            foreach (var collection in ready)
            {
                ordered.Add(collection);
                pending.Remove(collection.Name);
            }
        }

        return ordered;
    }

    internal static IReadOnlyList<SchemaChange> Diff(IReadOnlyList<CreateCollectionRequest> before, IReadOnlyList<CreateCollectionRequest> after)
    {
        var changes = new List<SchemaChange>();
        var current = before.ToDictionary(static collection => collection.Name, StringComparer.Ordinal);
        var wanted = after.ToDictionary(static collection => collection.Name, StringComparer.Ordinal);
        foreach (var collection in after.OrderBy(static collection => collection.Name, StringComparer.Ordinal))
        {
            if (!current.TryGetValue(collection.Name, out var actual))
            {
                changes.Add(new SchemaChange("add", "collection", collection.Name, null,
                    $"{Mode(collection.Mode)} with {(collection.Fields ?? []).Count} field(s), {(collection.Indexes ?? []).Count} index(es) and {(collection.Relations ?? []).Count} relation(s)"));
                continue;
            }

            if (actual.Mode != collection.Mode)
            {
                changes.Add(new SchemaChange("change", "collection", collection.Name, null, $"mode {Mode(actual.Mode)} -> {Mode(collection.Mode)}"));
            }

            if (actual.Description != collection.Description)
            {
                changes.Add(new SchemaChange("change", "collection", collection.Name, null, "description changed"));
            }

            Compare(changes, "field", collection.Name, collection.Fields, actual.Fields, static field => field.Name, Describe, FieldDifferences);
            Compare(changes, "index", collection.Name, collection.Indexes, actual.Indexes, static index => index.Name, Describe, IndexDifferences);
            Compare(changes, "relation", collection.Name, collection.Relations, actual.Relations, static relation => relation.Name, Describe, RelationDifferences);
        }

        changes.AddRange(before
            .Where(collection => !wanted.ContainsKey(collection.Name))
            .OrderBy(static collection => collection.Name, StringComparer.Ordinal)
            .Select(static collection => new SchemaChange("remove", "collection", collection.Name, null, $"{Mode(collection.Mode)} with {(collection.Fields ?? []).Count} field(s)")));
        return changes;
    }

    internal static string Format(SchemaChange change)
    {
        var sign = change.Action switch
        {
            "add" => "+",
            "remove" => "-",
            string => "~",
        };
        var subject = change.Name is null ? $"collection '{change.Collection}'" : $"{change.Kind} '{change.Collection}.{change.Name}'";
        return $"{sign} {subject}  {change.Detail}";
    }

    private static void Compare<T>(
        List<SchemaChange> changes,
        string kind,
        string collection,
        IReadOnlyList<T>? after,
        IReadOnlyList<T>? before,
        Func<T, string> name,
        Func<T, string> describe,
        Func<T, T, string> differences)
    {
        var current = (before ?? []).ToDictionary(name, StringComparer.Ordinal);
        var wanted = (after ?? []).ToDictionary(name, StringComparer.Ordinal);
        foreach (var item in (after ?? []).OrderBy(name, StringComparer.Ordinal))
        {
            if (!current.TryGetValue(name(item), out var actual))
            {
                changes.Add(new SchemaChange("add", kind, collection, name(item), describe(item)));
            }
            else if (differences(actual, item) is { Length: > 0 } detail)
            {
                changes.Add(new SchemaChange("change", kind, collection, name(item), detail));
            }
        }

        changes.AddRange((before ?? [])
            .Where(item => !wanted.ContainsKey(name(item)))
            .OrderBy(name, StringComparer.Ordinal)
            .Select(item => new SchemaChange("remove", kind, collection, name(item), describe(item))));
    }

    private static string Describe(FieldDefinition field) =>
        string.Join(' ', new[]
        {
            field.Required ? "required" : null,
            field.Unique ? "unique" : null,
            field.Searchable ? "searchable" : null,
            field.Type.ToString().ToLowerInvariant(),
            field.RefCollection is { } target ? $"-> {target}" : null,
        }.OfType<string>());

    private static string Describe(IndexDefinition index) =>
        $"{(index.Unique ? "unique " : string.Empty)}on {string.Join(", ", index.Fields)}";

    private static string Describe(RelationDefinition relation) =>
        $"{relation.LocalField} -> {relation.TargetCollection}.{relation.TargetField}{(relation.Many ? " (many)" : string.Empty)}";

    private static string FieldDifferences(FieldDefinition actual, FieldDefinition wanted)
    {
        var differences = new List<string>();
        Note(differences, "type", actual.Type, wanted.Type);
        Note(differences, "required", actual.Required, wanted.Required);
        Note(differences, "unique", actual.Unique, wanted.Unique);
        Note(differences, "refCollection", actual.RefCollection, wanted.RefCollection);
        Note(differences, "onDelete", actual.OnDelete, wanted.OnDelete);
        Note(differences, "defaultValue", actual.DefaultValue, wanted.DefaultValue);
        Note(differences, "searchable", actual.Searchable, wanted.Searchable);
        Note(differences, "min", actual.Min, wanted.Min);
        Note(differences, "max", actual.Max, wanted.Max);
        Note(differences, "minLength", actual.MinLength, wanted.MinLength);
        Note(differences, "maxLength", actual.MaxLength, wanted.MaxLength);
        Note(differences, "allowedValues", FormatValues(actual.AllowedValues), FormatValues(wanted.AllowedValues));
        return string.Join(", ", differences);
    }

    private static string IndexDifferences(IndexDefinition actual, IndexDefinition wanted)
    {
        var differences = new List<string>();
        Note(differences, "fields", string.Join(", ", actual.Fields), string.Join(", ", wanted.Fields));
        Note(differences, "unique", actual.Unique, wanted.Unique);
        return string.Join(", ", differences);
    }

    private static string RelationDifferences(RelationDefinition actual, RelationDefinition wanted)
    {
        var differences = new List<string>();
        Note(differences, "targetCollection", actual.TargetCollection, wanted.TargetCollection);
        Note(differences, "localField", actual.LocalField, wanted.LocalField);
        Note(differences, "targetField", actual.TargetField, wanted.TargetField);
        Note(differences, "many", actual.Many, wanted.Many);
        return string.Join(", ", differences);
    }

    private static string? FormatValues(IReadOnlyList<string>? values) =>
        values is null ? null : JsonSerializer.Serialize(values);

    private static void Note<T>(List<string> differences, string name, T actual, T wanted)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, wanted))
        {
            differences.Add($"{name} {Value(actual)} -> {Value(wanted)}");
        }
    }

    private static string Value<T>(T value) =>
        value switch
        {
            null => "unset",
            bool flag => flag ? "true" : "false",
            Enum named => named.ToString().ToLowerInvariant(),
            T other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? "unset",
        };

    private static string Mode(CollectionMode mode) => mode.ToString().ToLowerInvariant();
}
