using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record SchemaEditField(
    string Name,
    string Type,
    bool Required,
    bool Unique,
    bool Searchable,
    string Default,
    string Min,
    string Max,
    string MinLength,
    string MaxLength,
    string Allowed,
    string RefCollection,
    string OnDelete,
    string Origin,
    bool Removed)
{
    public bool IsNew => Origin.Length == 0;

    public static SchemaEditField Blank(string type = nameof(FieldType.Text)) =>
        new(string.Empty, type, false, false, false, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, nameof(OnDeleteAction.Restrict), string.Empty, false);

    public static SchemaEditField From(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return new SchemaEditField(
            field.Name,
            field.Type.ToString(),
            field.Required,
            field.Unique,
            field.Searchable,
            field.DefaultValue ?? string.Empty,
            Number(field.Min),
            Number(field.Max),
            Number(field.MinLength),
            Number(field.MaxLength),
            field.AllowedValues is { Count: > 0 } allowed ? string.Join(", ", allowed) : string.Empty,
            field.RefCollection ?? string.Empty,
            field.OnDelete.ToString(),
            field.Name,
            false);
    }

    private static string Number(double? value) => value is { } number ? number.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private static string Number(int? value) => value is { } number ? number.ToString(CultureInfo.InvariantCulture) : string.Empty;
}

public sealed record SchemaEditIndex(string Name, string Fields, bool Unique, string Origin, bool Removed)
{
    public bool IsNew => Origin.Length == 0;

    public static SchemaEditIndex From(IndexDefinition index)
    {
        ArgumentNullException.ThrowIfNull(index);
        return new SchemaEditIndex(index.Name, string.Join(", ", index.Fields), index.Unique, index.Name, false);
    }
}

public sealed record SchemaEditRelation(string Name, string Target, string LocalField, string TargetField, bool Many, string Origin, bool Removed)
{
    public bool IsNew => Origin.Length == 0;

    public static SchemaEditRelation From(RelationDefinition relation)
    {
        ArgumentNullException.ThrowIfNull(relation);
        return new SchemaEditRelation(relation.Name, relation.TargetCollection, relation.LocalField, relation.TargetField, relation.Many, relation.Name, false);
    }
}

public sealed record SchemaEdit(
    string Collection,
    string Base,
    IReadOnlyList<SchemaEditField> Fields,
    IReadOnlyList<SchemaEditIndex> Indexes,
    IReadOnlyList<SchemaEditRelation> Relations)
{
    public const int MaxFields = 128;

    public string Focus { get; init; } = string.Empty;

    public string Notice { get; init; } = string.Empty;

    public bool Reviewing { get; init; }

    public string Restored { get; init; } = string.Empty;

    public CollectionDefinition? BaseSchema { get; init; }

    public IReadOnlyList<SchemaConflict> Conflicts { get; init; } = [];

    public static SchemaEdit From(CollectionDefinition collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        return new SchemaEdit(
            collection.Name,
            Fingerprint(collection),
            [.. collection.Fields.Select(SchemaEditField.From)],
            [.. collection.Indexes.Select(SchemaEditIndex.From)],
            [.. collection.Relations.Select(SchemaEditRelation.From)])
        {
            BaseSchema = collection,
        };
    }

    public string BaseJson() => BaseSchema is null ? string.Empty : JsonSerializer.Serialize(BaseSchema, DashboardJson.Options);

    public string ConflictsJson() => Conflicts.Count == 0 ? string.Empty : JsonSerializer.Serialize(Conflicts, DashboardJson.Options);

    public static CollectionDefinition? ParseBase(string json, string collection)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 256 * 1024)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<CollectionDefinition>(json, DashboardJson.Options) is { Fields: not null, Indexes: not null, Relations: not null } parsed
                && string.Equals(parsed.Name, collection, StringComparison.Ordinal)
                ? parsed
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static IReadOnlyList<SchemaConflict> ParseConflicts(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 256 * 1024)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<SchemaConflict>>(json, DashboardJson.Options) is { } parsed
                ? [.. parsed.Where(static conflict => conflict is { Field.Length: > 0 }).Select(static conflict => conflict with { Theirs = conflict.Theirs is null ? null : Clean(conflict.Theirs) }).Take(MaxFields)]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Fingerprint(CollectionDefinition collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var json = JsonSerializer.Serialize(collection with { Description = null }, DashboardJson.Options);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];
    }

    public string ToJson() =>
        JsonSerializer.Serialize(new SchemaEditSnapshot(Collection, Base, Fields, Indexes, Relations, BaseSchema, Conflicts.Count == 0 ? null : Conflicts), DashboardJson.Options);

    public static SchemaEdit? FromJson(string json, string collection)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 256 * 1024)
        {
            return null;
        }

        SchemaEditSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<SchemaEditSnapshot>(json, DashboardJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }

        if (snapshot is not { Fields: not null, Indexes: not null, Relations: not null } || !string.Equals(snapshot.Collection, collection, StringComparison.Ordinal))
        {
            return null;
        }

        if (snapshot.Fields.Count > MaxFields || snapshot.Fields.Any(static field => field is null) || snapshot.Indexes.Any(static index => index is null) || snapshot.Relations.Any(static relation => relation is null))
        {
            return null;
        }

        return new SchemaEdit(
            snapshot.Collection,
            snapshot.Base ?? string.Empty,
            [.. snapshot.Fields.Select(Clean)],
            [.. snapshot.Indexes.Select(static index => index with { Name = index.Name ?? string.Empty, Fields = index.Fields ?? string.Empty, Origin = index.Origin ?? string.Empty })],
            [.. snapshot.Relations.Select(static relation => relation with
            {
                Name = relation.Name ?? string.Empty,
                Target = relation.Target ?? string.Empty,
                LocalField = relation.LocalField ?? string.Empty,
                TargetField = relation.TargetField ?? string.Empty,
                Origin = relation.Origin ?? string.Empty,
            })])
        {
            BaseSchema = snapshot.BaseSchema is { Fields: not null, Indexes: not null, Relations: not null } schema && string.Equals(schema.Name, collection, StringComparison.Ordinal) ? schema : null,
            Conflicts = snapshot.Conflicts is { } conflicts ? [.. conflicts.Where(static conflict => conflict is { Field.Length: > 0 }).Select(static conflict => conflict with { Theirs = conflict.Theirs is null ? null : Clean(conflict.Theirs) }).Take(MaxFields)] : [],
        };
    }

    private static SchemaEditField Clean(SchemaEditField field) => field with
    {
        Name = field.Name ?? string.Empty,
        Type = field.Type ?? nameof(FieldType.Text),
        Default = field.Default ?? string.Empty,
        Min = field.Min ?? string.Empty,
        Max = field.Max ?? string.Empty,
        MinLength = field.MinLength ?? string.Empty,
        MaxLength = field.MaxLength ?? string.Empty,
        Allowed = field.Allowed ?? string.Empty,
        RefCollection = field.RefCollection ?? string.Empty,
        OnDelete = field.OnDelete ?? nameof(OnDeleteAction.Restrict),
        Origin = field.Origin ?? string.Empty,
    };

    private sealed record SchemaEditSnapshot(
        string Collection,
        string? Base,
        IReadOnlyList<SchemaEditField> Fields,
        IReadOnlyList<SchemaEditIndex> Indexes,
        IReadOnlyList<SchemaEditRelation> Relations,
        CollectionDefinition? BaseSchema,
        IReadOnlyList<SchemaConflict>? Conflicts);
}

public sealed record SchemaConflict(string Field, SchemaEditField? Theirs);
