using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public readonly union SchemaTemplateInput(SchemaTemplateRequest, SchemaInputInvalid);

public static class SchemaDraftRules
{
    public const string FileName = "terrascale.schema.json";
    public const int MaxVersion = 1_000_000;
    public const int MaxCollections = 500;
    public const int MaxFields = 256;
    public const int MaxIndexes = 32;
    public const int MaxIndexFields = 8;
    public const int MaxRelations = 32;
    public const int MaxAllowedValues = 256;
    public const int MaxDefinitionBytes = 1536 * 1024;
    public const int MaxVisualFields = 64;
    public const int MaxVisualIndexes = 16;
    public const int MaxVisualRelations = 16;

    private static readonly HashSet<string> ReservedFields = new(StringComparer.Ordinal) { "id", "createdAt", "updatedAt", "_data", "_extra" };

    private static readonly HashSet<string> SystemPaths = new(StringComparer.Ordinal) { "id", "createdAt", "updatedAt" };

    public static JsonSerializerOptions FileJson { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        MaxDepth = 64,
    };

    private static JsonSerializerOptions CompactJson { get; } = new(FileJson) { WriteIndented = false };

    public static SchemaTemplateRequest Blank(string name = "app", int version = 1) =>
        new(name, version, [new CreateCollectionRequest("items", CollectionMode.Schema, [new FieldDefinition("title", FieldType.Text, Required: true, MaxLength: 200)])]);

    public static string ToJson(SchemaTemplateRequest template) => JsonSerializer.Serialize(Normalize(template), FileJson) + "\n";

    public static string ToCompactJson(SchemaTemplateRequest template) => JsonSerializer.Serialize(Normalize(template), CompactJson);

    public static string ToJson(SchemaTemplateInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return ToJson(new SchemaTemplateRequest(info.Name, info.Version, info.Collections));
    }

    public static string DownloadHref(string json) => "data:application/json;charset=utf-8," + Uri.EscapeDataString(json);

    public static SchemaTemplateInput FromJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new SchemaInputInvalid("Paste a schema file such as terrascale.schema.json.");
        }

        if (text.Length > MaxDefinitionBytes * 2)
        {
            return new SchemaInputInvalid($"The schema file must be at most {MaxDefinitionBytes / 1024} KiB.");
        }

        SchemaTemplateRequest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<SchemaTemplateRequest>(text, FileJson);
        }
        catch (JsonException error)
        {
            return new SchemaInputInvalid(error.LineNumber is { } line
                ? $"The JSON is invalid near line {(line + 1).ToString(CultureInfo.InvariantCulture)}."
                : "The JSON is invalid.");
        }

        if (parsed is not { Name: not null, Collections: not null } || parsed.Collections.Any(static collection => collection is null))
        {
            return new SchemaInputInvalid("Use the schema file format: {\"name\", \"version\", \"collections\"}.");
        }

        return Normalize(parsed);
    }

    public static SchemaTemplateRequest Normalize(SchemaTemplateRequest template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template with
        {
            Collections = [.. template.Collections.Select(static collection => collection with
            {
                Fields = collection.Fields is { Count: > 0 } fields ? [.. fields.Where(static field => field is not null)] : null,
                Indexes = collection.Indexes is { Count: > 0 } indexes ? [.. indexes.Where(static index => index is not null)] : null,
                Relations = collection.Relations is { Count: > 0 } relations ? [.. relations.Where(static relation => relation is not null)] : null,
            })],
        };
    }

    public static bool FitsVisual(CreateCollectionRequest collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        return (collection.Fields?.Count ?? 0) <= MaxVisualFields
            && (collection.Indexes?.Count ?? 0) <= MaxVisualIndexes
            && (collection.Relations?.Count ?? 0) <= MaxVisualRelations;
    }

    public static bool IsName(string? value) =>
        value is { Length: > 0 and <= 63 }
        && value[0] is >= 'a' and <= 'z'
        && value.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    public static SchemaTemplateRequest FromCollections(string name, int version, IReadOnlyList<CollectionDefinition> collections)
    {
        ArgumentNullException.ThrowIfNull(collections);
        return new SchemaTemplateRequest(
            name,
            version,
            [.. collections.OrderBy(static collection => collection.Name, StringComparer.Ordinal).Select(static collection => new CreateCollectionRequest(
                collection.Name,
                collection.Mode,
                collection.Fields.Count > 0 ? collection.Fields : null,
                collection.Indexes.Count > 0 ? collection.Indexes : null,
                collection.Relations.Count > 0 ? collection.Relations : null)
            {
                Description = collection.Description,
            })]);
    }

    public static IReadOnlyList<string> Check(SchemaTemplateRequest template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var issues = new List<string>();
        if (!IsName(template.Name))
        {
            issues.Add("Name the template with lowercase letters, digits and underscores, starting with a letter.");
        }

        if (template.Version is < 1 or > MaxVersion)
        {
            issues.Add($"Use a version from 1 to {MaxVersion.ToString("N0", CultureInfo.InvariantCulture)}.");
        }

        if (template.Collections.Count == 0)
        {
            issues.Add("Add at least one collection.");
        }

        if (template.Collections.Count > MaxCollections)
        {
            issues.Add($"A template holds at most {MaxCollections} collections; this one has {template.Collections.Count}.");
        }

        var byName = new Dictionary<string, CreateCollectionRequest>(StringComparer.Ordinal);
        foreach (var collection in template.Collections)
        {
            if (!IsName(collection.Name))
            {
                issues.Add($"Collection '{collection.Name}' needs a lowercase name such as orders.");
            }
            else if (!byName.TryAdd(collection.Name, collection))
            {
                issues.Add($"Collection '{collection.Name}' is declared twice.");
            }
        }

        foreach (var collection in template.Collections)
        {
            CheckCollection(collection, byName, issues);
        }

        if (issues.Count == 0 && ToCompactJson(template).Length is var size && size > MaxDefinitionBytes)
        {
            issues.Add($"The template may have at most {MaxDefinitionBytes / 1024} KiB; this one has {(size + 1023) / 1024} KiB. Shorten descriptions and allowed values, or publish fewer collections.");
        }

        return issues;
    }

    private static void CheckCollection(CreateCollectionRequest collection, Dictionary<string, CreateCollectionRequest> byName, List<string> issues)
    {
        var fields = collection.Fields ?? [];
        var indexes = collection.Indexes ?? [];
        var relations = collection.Relations ?? [];
        if (collection.Description?.Trim().ReplaceLineEndings("\n").Length > 500)
        {
            issues.Add($"Shorten the description of '{collection.Name}' to 500 characters or fewer.");
        }

        if (collection.Mode == CollectionMode.Schemaless && fields.Count > 0)
        {
            issues.Add($"Schemaless collection '{collection.Name}' cannot declare typed fields. Switch it to Schema or Hybrid.");
        }

        if (fields.Count > MaxFields || indexes.Count > MaxIndexes || relations.Count > MaxRelations)
        {
            issues.Add($"Collection '{collection.Name}' holds at most {MaxFields} fields, {MaxIndexes} indexes and {MaxRelations} relations.");
        }

        var declared = new Dictionary<string, FieldDefinition>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var label = $"{collection.Name}.{field.Name}";
            if (!IsName(field.Name))
            {
                issues.Add($"Field '{label}' needs a lowercase name such as full_name.");
                continue;
            }

            if (ReservedFields.Contains(field.Name))
            {
                issues.Add($"Field '{label}' uses a reserved name.");
            }

            if (!declared.TryAdd(field.Name, field))
            {
                issues.Add($"Field '{label}' is declared twice.");
            }

            CheckField(label, field, byName, issues);
        }

        var indexNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in indexes)
        {
            var label = $"{collection.Name}.{index.Name}";
            if (!IsName(index.Name) || !indexNames.Add(index.Name))
            {
                issues.Add($"Index '{label}' needs a unique lowercase name.");
            }

            if (index.Fields is not { Count: > 0 and <= MaxIndexFields })
            {
                issues.Add($"Index '{label}' lists 1 to {MaxIndexFields} fields.");
                continue;
            }

            foreach (var path in index.Fields.Where(path => !Resolves(collection, declared, path)))
            {
                issues.Add($"Index '{label}' uses '{path}', which is not a field of '{collection.Name}'.");
            }
        }

        var relationNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relation in relations)
        {
            var label = $"{collection.Name}.{relation.Name}";
            if (!IsName(relation.Name) || !relationNames.Add(relation.Name))
            {
                issues.Add($"Relation '{label}' needs a unique lowercase name.");
            }

            if (!byName.TryGetValue(relation.TargetCollection ?? string.Empty, out var target))
            {
                issues.Add($"Relation '{label}' must target a collection in this template.");
                continue;
            }

            if (!Resolves(collection, declared, relation.LocalField))
            {
                issues.Add($"Relation '{label}' uses '{relation.LocalField}', which is not a field of '{collection.Name}'.");
            }

            var targetFields = (target.Fields ?? []).Where(static field => field is not null).DistinctBy(static field => field.Name).ToDictionary(static field => field.Name, StringComparer.Ordinal);
            if (!Resolves(target, targetFields, relation.TargetField))
            {
                issues.Add($"Relation '{label}' target field '{relation.TargetField}' is not a field of '{target.Name}'.");
            }
        }
    }

    private static void CheckField(string label, FieldDefinition field, Dictionary<string, CreateCollectionRequest> byName, List<string> issues)
    {
        var isRef = field.Type == FieldType.Ref;
        var isNumber = field.Type is FieldType.Whole or FieldType.Real;
        var isText = field.Type == FieldType.Text;
        if (isRef && !byName.ContainsKey(field.RefCollection ?? string.Empty))
        {
            issues.Add($"Ref field '{label}' must point to a collection in this template.");
        }

        if (isRef && field.Required && field.OnDelete == OnDeleteAction.SetNull)
        {
            issues.Add($"Ref field '{label}' cannot be required with on delete SetNull.");
        }

        if (!isRef && field.RefCollection is not null)
        {
            issues.Add($"Field '{label}' sets a ref collection but its type is {field.Type}.");
        }

        if (!isNumber && (field.Min is not null || field.Max is not null))
        {
            issues.Add($"Field '{label}' may set minimum and maximum only as Whole or Real.");
        }

        if (field.Min is { } min && field.Max is { } max && min > max)
        {
            issues.Add($"Field '{label}' minimum must not exceed its maximum.");
        }

        if (!isText && (field.MinLength is not null || field.MaxLength is not null || field.AllowedValues is not null))
        {
            issues.Add($"Field '{label}' may set lengths and allowed values only as Text.");
        }

        if (field.MinLength is < 0 || field.MaxLength is < 0 || (field.MinLength is { } low && field.MaxLength is { } high && low > high))
        {
            issues.Add($"Field '{label}' lengths must be zero or more, minimum first.");
        }

        if (field.AllowedValues is { } allowed && (allowed.Count is 0 or > MaxAllowedValues))
        {
            issues.Add($"Field '{label}' lists 1 to {MaxAllowedValues} allowed values.");
        }

        if (field.DefaultValue is { } value && !DefaultFits(field.Type, value))
        {
            issues.Add($"Field '{label}' default does not match its {field.Type} type.");
        }
    }

    private static bool DefaultFits(FieldType type, string raw)
    {
        if (type == FieldType.Whole)
        {
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        }

        if (type == FieldType.Real)
        {
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real);
        }

        if (type == FieldType.Bool)
        {
            return raw is "0" or "1" || bool.TryParse(raw, out _);
        }

        if (type == FieldType.DateTime)
        {
            return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);
        }

        return !raw.Contains('\0');
    }

    private static bool Resolves(CreateCollectionRequest collection, Dictionary<string, FieldDefinition> declared, string? path)
    {
        if (path is not { Length: > 0 })
        {
            return false;
        }

        if (SystemPaths.Contains(path))
        {
            return true;
        }

        var dot = path.IndexOf('.', StringComparison.Ordinal);
        return declared.TryGetValue(dot < 0 ? path : path[..dot], out var field)
            ? dot < 0 || field.Type == FieldType.Json
            : collection.Mode is CollectionMode.Hybrid or CollectionMode.Schemaless;
    }
}
