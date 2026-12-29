using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public static class SchemaTemplateValidator
{
    public const int MaxVersion = 1_000_000;
    public const int MaxCollections = DocumentEngine.MaxCollectionsPerSchema;
    public const int MaxFields = 256;
    public const int MaxIndexes = 32;
    public const int MaxIndexFields = 8;
    public const int MaxRelations = 32;
    public const int MaxAllowedValues = 256;
    public const int MaxDefinitionBytes = 1536 * 1024;

    private static readonly HashSet<string> ReservedFields = new(StringComparer.Ordinal) { "id", "createdAt", "updatedAt", "_data", "_extra" };

    private static readonly HashSet<string> SystemPaths = new(StringComparer.Ordinal) { "id", "createdAt", "updatedAt" };

    public static ValidateSchemaTemplateOutcome Validate(SchemaTemplateRequest? request)
    {
        if (request is null)
        {
            return Invalid("A schema template requires name, version and collections.");
        }

        if (!Identifiers.IsValidName(request.Name))
        {
            return Invalid("Template name must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        if (request.Version is < 1 or > MaxVersion)
        {
            return Invalid($"Template version must be an integer between 1 and {MaxVersion}.");
        }

        if (request.Collections is not { Count: > 0 } collections)
        {
            return Invalid("A schema template must declare at least one collection.");
        }

        if (collections.Count > MaxCollections)
        {
            return Invalid($"A schema template may declare at most {MaxCollections} collections; this one declares {collections.Count}. Publish up to {MaxCollections} of them and add the others to each database with collections/bulk/create, up to {DocumentEngine.MaxCollectionsPerRequest} per request.");
        }

        var normalized = new List<CreateCollectionRequest>(collections.Count);
        var byName = new Dictionary<string, CreateCollectionRequest>(StringComparer.Ordinal);
        foreach (var collection in collections)
        {
            if (collection is null || !Identifiers.IsValidName(collection.Name))
            {
                return Invalid("Every collection requires a name matching ^[a-z][a-z0-9_]{0,62}$.");
            }

            if (!Enum.IsDefined(collection.Mode))
            {
                return Invalid($"Collection '{collection.Name}' has an unknown mode.");
            }

            var description = CollectionDescription.Normalize(collection.Description);
            if (CollectionDescription.Validate(description) is { } problem)
            {
                return Invalid(problem);
            }

            var entry = collection with
            {
                Description = collection.Description is null ? null : description ?? string.Empty,
                Fields = collection.Fields ?? [],
                Indexes = collection.Indexes ?? [],
                Relations = collection.Relations ?? [],
            };
            if (!byName.TryAdd(entry.Name, entry))
            {
                return Invalid($"Collection '{entry.Name}' is declared more than once.");
            }

            normalized.Add(entry);
        }

        foreach (var collection in normalized)
        {
            if (ValidateCollection(collection, byName) is { } error)
            {
                return Invalid(error);
            }
        }

        var result = new SchemaTemplateRequest(request.Name, request.Version, normalized);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result.Collections, ServerJson.Options).Length;
        return bytes > MaxDefinitionBytes
            ? Invalid($"A template definition may have at most {MaxDefinitionBytes / 1024} KiB; this one has {(bytes + 1023) / 1024} KiB. Shorten descriptions and allowedValues, or publish fewer collections and add the others to each database with collections/bulk/create, up to {DocumentEngine.MaxCollectionsPerRequest} per request.")
            : result;
    }

    private static string? ValidateCollection(CreateCollectionRequest collection, Dictionary<string, CreateCollectionRequest> byName)
    {
        var fields = collection.Fields ?? [];
        var indexes = collection.Indexes ?? [];
        var relations = collection.Relations ?? [];
        if (collection.Mode == CollectionMode.Schemaless && fields.Count > 0)
        {
            return $"Schemaless collection '{collection.Name}' cannot declare typed fields; use Schema or Hybrid mode.";
        }

        if (fields.Count > MaxFields || indexes.Count > MaxIndexes || relations.Count > MaxRelations)
        {
            return $"Collection '{collection.Name}' may declare at most {MaxFields} fields, {MaxIndexes} indexes and {MaxRelations} relations.";
        }

        var declared = new Dictionary<string, FieldDefinition>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (ValidateField(collection.Name, field, byName) is { } fieldError)
            {
                return fieldError;
            }

            if (!declared.TryAdd(field.Name, field))
            {
                return $"Field '{collection.Name}.{field.Name}' is declared more than once.";
            }
        }

        var indexNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in indexes)
        {
            if (index is null || !Identifiers.IsValidName(index.Name) || !indexNames.Add(index.Name))
            {
                return $"Every index in '{collection.Name}' requires a unique name matching ^[a-z][a-z0-9_]{{0,62}}$.";
            }

            if (index.Fields is not { Count: > 0 and <= MaxIndexFields } indexFields)
            {
                return $"Index '{collection.Name}.{index.Name}' must list between 1 and {MaxIndexFields} fields.";
            }

            foreach (var path in indexFields)
            {
                if (!ResolvesPath(collection, declared, path))
                {
                    return $"Index '{collection.Name}.{index.Name}' uses '{path}', which is not a declared field of the collection.";
                }
            }
        }

        var relationNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relation in relations)
        {
            if (ValidateRelation(collection, declared, relation, relationNames, byName) is { } relationError)
            {
                return relationError;
            }
        }

        return null;
    }

    private static string? ValidateField(string collection, FieldDefinition? field, Dictionary<string, CreateCollectionRequest> byName)
    {
        if (field is null || !Identifiers.IsValidName(field.Name))
        {
            return $"Every field in '{collection}' requires a name matching ^[a-z][a-z0-9_]{{0,62}}$.";
        }

        var label = collection + "." + field.Name;
        if (ReservedFields.Contains(field.Name))
        {
            return $"Field '{label}' uses a reserved name.";
        }

        if (!Enum.IsDefined(field.Type) || !Enum.IsDefined(field.OnDelete))
        {
            return $"Field '{label}' has an unknown type or onDelete action.";
        }

        if (field.Type == FieldType.Ref)
        {
            if (field.RefCollection is not { } target || !byName.ContainsKey(target))
            {
                return $"Ref field '{label}' must reference a collection declared in the same template.";
            }

            if (field.Required && field.OnDelete == OnDeleteAction.SetNull)
            {
                return $"Ref field '{label}' cannot be both required and onDelete SetNull.";
            }
        }
        else if (field.RefCollection is not null)
        {
            return $"Field '{label}' declares refCollection but its type is not Ref.";
        }

        return ValidateConstraints(label, field) ?? ValidateDefault(label, field);
    }

    private static string? ValidateConstraints(string label, FieldDefinition field)
    {
        var numeric = field.Type is FieldType.Whole or FieldType.Real;
        if ((field.Min is not null || field.Max is not null) && !numeric)
        {
            return $"Field '{label}' may declare min and max only when its type is Whole or Real.";
        }

        if (field.Min is { } min && !double.IsFinite(min) || field.Max is { } max && !double.IsFinite(max))
        {
            return $"Field '{label}' min and max must be finite numbers.";
        }

        if (field.Min is { } lo && field.Max is { } hi && lo > hi)
        {
            return $"Field '{label}' min must be less than or equal to max.";
        }

        var textual = field.Type == FieldType.Text;
        if ((field.MinLength is not null || field.MaxLength is not null || field.AllowedValues is not null) && !textual)
        {
            return $"Field '{label}' may declare minLength, maxLength and allowedValues only when its type is Text.";
        }

        if (field.MinLength is < 0 || field.MaxLength is < 0
            || field.MinLength is { } minLength && field.MaxLength is { } maxLength && minLength > maxLength)
        {
            return $"Field '{label}' minLength and maxLength must be non-negative and ordered.";
        }

        if (field.AllowedValues is { } allowed
            && (allowed.Count is 0 or > MaxAllowedValues || allowed.Any(static value => value is null || value.Contains('\0'))))
        {
            return $"Field '{label}' allowedValues must list 1 to {MaxAllowedValues} values without null or NUL characters.";
        }

        return null;
    }

    private static string? ValidateDefault(string label, FieldDefinition field)
    {
        if (field.DefaultValue is not { } raw)
        {
            return null;
        }

        return IsValidDefault(field.Type, raw, field.Required) ? null : $"Field '{label}' defaultValue does not match its {field.Type} type.";
    }

    private static bool IsValidDefault(FieldType type, string raw, bool required)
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

        if (type == FieldType.Json)
        {
            return IsJson(raw, required);
        }

        return type == FieldType.Ref ? Identifiers.IsValidDocumentId(raw) : !raw.Contains('\0');
    }

    private static bool IsJson(string raw, bool required)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return !(required && document.RootElement.ValueKind == JsonValueKind.Null);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ValidateRelation(
        CreateCollectionRequest collection,
        Dictionary<string, FieldDefinition> declared,
        RelationDefinition? relation,
        HashSet<string> names,
        Dictionary<string, CreateCollectionRequest> byName)
    {
        if (relation is null || !Identifiers.IsValidName(relation.Name) || !names.Add(relation.Name))
        {
            return $"Every relation in '{collection.Name}' requires a unique name matching ^[a-z][a-z0-9_]{{0,62}}$.";
        }

        var label = collection.Name + "." + relation.Name;
        if (relation.TargetCollection is not { } targetName || !byName.TryGetValue(targetName, out var target))
        {
            return $"Relation '{label}' must target a collection declared in the same template.";
        }

        if (!ResolvesPath(collection, declared, relation.LocalField))
        {
            return $"Relation '{label}' localField '{relation.LocalField}' is not a declared field of '{collection.Name}'.";
        }

        var targetFields = (target.Fields ?? []).ToDictionary(static field => field.Name, StringComparer.Ordinal);
        return ResolvesPath(target, targetFields, relation.TargetField)
            ? null
            : $"Relation '{label}' targetField '{relation.TargetField}' is not a declared field of '{target.Name}'.";
    }

    private static bool ResolvesPath(CreateCollectionRequest collection, Dictionary<string, FieldDefinition> declared, string? path)
    {
        if (!Identifiers.IsValidFieldPath(path) || path is null)
        {
            return false;
        }

        if (SystemPaths.Contains(path))
        {
            return true;
        }

        var dot = path.IndexOf('.', StringComparison.Ordinal);
        var root = dot < 0 ? path : path[..dot];
        if (declared.TryGetValue(root, out var field))
        {
            return dot < 0 || field.Type == FieldType.Json;
        }

        return collection.Mode is CollectionMode.Hybrid or CollectionMode.Schemaless;
    }

    private static SchemaTemplateInvalid Invalid(string message) => new(message);
}
