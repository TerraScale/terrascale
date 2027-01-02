using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct SchemaValidationError(string Message);

public readonly union ValidateSchemaOutcome(CollectionDefinition, SchemaValidationError);

public readonly record struct FieldExpression(string Sql);

public readonly record struct FieldPathError(string Message);

public readonly union ResolveFieldOutcome(FieldExpression, FieldPathError);

public readonly record struct DefaultLiteral(object? Value);

public readonly union CoerceDefaultOutcome(DefaultLiteral, SchemaValidationError);

public readonly record struct DdlSql(string Sql);

public readonly union BuildDdlOutcome(DdlSql, SchemaValidationError);

internal static partial class SchemaCompiler
{
    public const string BootstrapSql = """
        CREATE TABLE IF NOT EXISTS _ts_collections (
            name TEXT PRIMARY KEY,
            definition TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    public static SchemaValidationError? ValidateShape(CreateCollectionRequest? request)
    {
        if (request is null)
        {
            return new SchemaValidationError("Collection definition is required.");
        }

        if (!Identifiers.IsValidName(request.Name))
        {
            return new SchemaValidationError("Collection name must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        if (CollectionDescription.Validate(CollectionDescription.Normalize(request.Description)) is { } error)
        {
            return new SchemaValidationError(error);
        }

        if (!Enum.IsDefined(request.Mode))
        {
            return new SchemaValidationError("Collection mode is invalid.");
        }

        for (var i = 0; i < (request.Fields?.Count ?? 0); i++)
        {
            if (ValidateFieldShape(request.Fields![i]) is { } fieldError)
            {
                return fieldError;
            }
        }

        for (var i = 0; i < (request.Indexes?.Count ?? 0); i++)
        {
            if (ValidateIndexShape(request.Indexes![i]) is { } indexError)
            {
                return indexError;
            }
        }

        for (var i = 0; i < (request.Relations?.Count ?? 0); i++)
        {
            if (ValidateRelationShape(request.Relations![i]) is { } relationError)
            {
                return relationError;
            }
        }

        return null;
    }

    public static SchemaValidationError? ValidateFieldShape(FieldDefinition? field)
    {
        if (field is null || field.Name is null)
        {
            return new SchemaValidationError("Every field requires a name and type.");
        }

        if (!Enum.IsDefined(field.Type) || !Enum.IsDefined(field.OnDelete))
        {
            return new SchemaValidationError($"Field '{field.Name}' has an invalid type or onDelete action.");
        }

        if (field.AllowedValues is { } allowed && allowed.Any(static v => v is null))
        {
            return new SchemaValidationError($"Field '{field.Name}' allowedValues cannot contain null.");
        }

        return null;
    }

    public static SchemaValidationError? ValidateIndexShape(IndexDefinition? index)
    {
        if (index is null || index.Name is null || index.Fields is null || index.Fields.Count == 0 || index.Fields.Any(static f => f is null))
        {
            return new SchemaValidationError("Every index requires a name and a non-empty list of field names.");
        }

        return null;
    }

    public static SchemaValidationError? ValidateRelationShape(RelationDefinition? relation)
    {
        if (relation is null || relation.Name is null || relation.TargetCollection is null || relation.LocalField is null || relation.TargetField is null)
        {
            return new SchemaValidationError("Every relation requires name, targetCollection, localField and targetField.");
        }

        return null;
    }

    public static ValidateSchemaOutcome Validate(
        CreateCollectionRequest request,
        IReadOnlyDictionary<string, CollectionDefinition> existingCollections)
    {
        if (ValidateShape(request) is { } shapeError)
        {
            return shapeError;
        }

        if (!Identifiers.IsValidName(request.Name))
        {
            return new SchemaValidationError("Collection name must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        var fields = request.Fields ?? [];
        var indexes = request.Indexes ?? [];
        var relations = request.Relations ?? [];

        if (request.Mode == CollectionMode.Schemaless && fields.Count > 0)
        {
            return new SchemaValidationError("Schemaless collections cannot declare typed columns; use Schema or Hybrid mode.");
        }

        var seenFields = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (!Identifiers.IsValidName(field.Name))
            {
                return new SchemaValidationError($"Field name '{field.Name}' is invalid.");
            }
            if (field.Name is "id" or "createdAt" or "updatedAt" or "_data" or "_extra")
            {
                return new SchemaValidationError($"Field name '{field.Name}' is reserved.");
            }
            if (!seenFields.Add(field.Name))
            {
                return new SchemaValidationError($"Duplicate field '{field.Name}'.");
            }
            if (field.Type == FieldType.Ref)
            {
                if (field.RefCollection is not { } refCollection || !Identifiers.IsValidName(refCollection))
                {
                    return new SchemaValidationError($"Ref field '{field.Name}' must specify a valid refCollection.");
                }
                if (refCollection != request.Name && !existingCollections.ContainsKey(refCollection))
                {
                    return new SchemaValidationError($"Referenced collection '{refCollection}' does not exist.");
                }
                if (field.OnDelete == OnDeleteAction.SetNull && field.Required)
                {
                    return new SchemaValidationError($"Ref field '{field.Name}' cannot be both Required and OnDelete=SetNull.");
                }
            }
            else if (field.RefCollection is not null)
            {
                return new SchemaValidationError($"Field '{field.Name}' specifies refCollection but its type is not Ref.");
            }

            if (ValidateConstraints(field) is { } constraintError)
            {
                return constraintError;
            }

            if (field.DefaultValue is not null)
            {
                var coercedDefault = CoerceDefault(field);
                var defaultError = coercedDefault switch
                {
                    DefaultLiteral => (SchemaValidationError?)null,
                    SchemaValidationError err => err,
                };
                if (defaultError is { } failedDefault)
                {
                    return failedDefault;
                }
            }
        }

        var definition = new CollectionDefinition(request.Name, request.Mode, fields, indexes, relations, CollectionDescription.Normalize(request.Description), request.SearchUndeclared);

        var seenIndexes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < indexes.Count; i++)
        {
            var idx = indexes[i];
            if (!Identifiers.IsValidName(idx.Name))
            {
                return new SchemaValidationError($"Index name '{idx.Name}' is invalid.");
            }
            if (!seenIndexes.Add(idx.Name))
            {
                return new SchemaValidationError($"Duplicate index '{idx.Name}'.");
            }
            if (idx.Fields is null || idx.Fields.Count == 0)
            {
                return new SchemaValidationError($"Index '{idx.Name}' must include at least one field.");
            }
            for (var j = 0; j < idx.Fields.Count; j++)
            {
                var resolved = ResolveFieldExpression(definition, idx.Fields[j], string.Empty);
                var indexError = resolved switch
                {
                    FieldExpression => (SchemaValidationError?)null,
                    FieldPathError err => new SchemaValidationError($"Index '{idx.Name}': {err.Message}"),
                };
                if (indexError is { } failedIndex)
                {
                    return failedIndex;
                }
            }
        }

        var seenRelations = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < relations.Count; i++)
        {
            var rel = relations[i];
            if (ValidateRelation(definition, rel, existingCollections) is { } relationError)
            {
                return relationError;
            }
            if (!seenRelations.Add(rel.Name))
            {
                return new SchemaValidationError($"Duplicate relation '{rel.Name}'.");
            }
        }

        return definition;
    }

    public static SchemaValidationError? ValidateRelation(
        CollectionDefinition source,
        RelationDefinition rel,
        IReadOnlyDictionary<string, CollectionDefinition> existingCollections)
    {
        if (!Identifiers.IsValidName(rel.Name))
        {
            return new SchemaValidationError($"Relation name '{rel.Name}' is invalid.");
        }
        if (!Identifiers.IsValidName(rel.TargetCollection))
        {
            return new SchemaValidationError($"Relation '{rel.Name}' has invalid targetCollection.");
        }
        if (!Identifiers.IsValidFieldPath(rel.LocalField) || !Identifiers.IsValidFieldPath(rel.TargetField))
        {
            return new SchemaValidationError($"Relation '{rel.Name}' has invalid localField or targetField.");
        }

        var localResolved = ResolveFieldExpression(source, rel.LocalField, string.Empty);
        var localError = localResolved switch
        {
            FieldExpression => (SchemaValidationError?)null,
            FieldPathError err => new SchemaValidationError($"Relation '{rel.Name}' localField: {err.Message}"),
        };
        if (localError is { } failedLocal)
        {
            return failedLocal;
        }

        var target = rel.TargetCollection == source.Name
            ? source
            : existingCollections.GetValueOrDefault(rel.TargetCollection);
        if (target is null)
        {
            return new SchemaValidationError($"Relation '{rel.Name}' targets collection '{rel.TargetCollection}', which does not exist.");
        }

        var targetResolved = ResolveFieldExpression(target, rel.TargetField, string.Empty);
        return targetResolved switch
        {
            FieldExpression => null,
            FieldPathError err => new SchemaValidationError($"Relation '{rel.Name}' targetField: {err.Message}"),
        };
    }

    public static CoerceDefaultOutcome CoerceDefault(FieldDefinition field)
    {
        if (field.DefaultValue is not { } raw)
        {
            return new DefaultLiteral(null);
        }

        var parsed = field.Type switch
        {
            FieldType.Text when raw.Contains('\0') => (CoerceDefaultOutcome)new SchemaValidationError($"Field '{field.Name}' defaultValue contains a NUL character."),
            FieldType.Text => new DefaultLiteral(raw),
            FieldType.Whole => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole)
                ? new DefaultLiteral(whole)
                : new SchemaValidationError($"Field '{field.Name}' defaultValue must be an integer."),
            FieldType.Real => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real)
                ? new DefaultLiteral(real)
                : new SchemaValidationError($"Field '{field.Name}' defaultValue must be a finite number."),
            FieldType.Bool => ParseBoolDefault(field, raw),
            FieldType.DateTime => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? new DefaultLiteral(QueryCompiler.FormatTimestamp(dt))
                : new SchemaValidationError($"Field '{field.Name}' defaultValue must be an ISO-8601 date-time string."),
            FieldType.Json => EngineJson.ParseElement(raw) switch
            {
                JsonElement { ValueKind: JsonValueKind.Null } when field.Required => new SchemaValidationError($"Required field '{field.Name}' cannot have a null defaultValue."),
                JsonElement { ValueKind: JsonValueKind.Null } => new DefaultLiteral(null),
                JsonElement value when DocumentEngine.HasUnpairedSurrogateEscape(JsonMarshal.GetRawUtf8Value(value)) => new SchemaValidationError($"Field '{field.Name}' defaultValue contains an unpaired surrogate escape."),
                JsonElement value when !DocumentCodec.AllNumbersFinite(value, 0) => new SchemaValidationError($"Field '{field.Name}' defaultValue contains a non-finite number."),
                JsonElement => new DefaultLiteral(raw),
                JsonParseFailed => new SchemaValidationError($"Field '{field.Name}' defaultValue must be valid JSON."),
            },
            FieldType.Ref => Identifiers.IsValidDocumentId(raw)
                ? new DefaultLiteral(raw)
                : new SchemaValidationError($"Field '{field.Name}' defaultValue must be a valid document id."),
            _ => throw new UnreachableException(),
        };

        return parsed switch
        {
            SchemaValidationError err => err,
            DefaultLiteral literal => CheckConstraints(field, literal.Value) is { } violation
                ? new SchemaValidationError($"Field '{field.Name}' defaultValue violates constraints: {violation}")
                : literal,
        };
    }

    public static string? CheckConstraints(FieldDefinition field, object? value) => value switch
    {
        long whole => CheckRange(field, whole),
        double real => CheckRange(field, real),
        string text when field.Type == FieldType.Text => CheckText(field, text),
        _ => null,
    };

    private static SchemaValidationError? ValidateConstraints(FieldDefinition field)
    {
        var numeric = field.Type is FieldType.Whole or FieldType.Real;
        if ((field.Min is not null || field.Max is not null) && !numeric)
        {
            return new SchemaValidationError($"Field '{field.Name}' may only declare min/max when its type is Whole or Real.");
        }
        if (field.Min is { } min && !double.IsFinite(min))
        {
            return new SchemaValidationError($"Field '{field.Name}' min must be a finite number.");
        }
        if (field.Max is { } max && !double.IsFinite(max))
        {
            return new SchemaValidationError($"Field '{field.Name}' max must be a finite number.");
        }
        if (field.Min is { } lo && field.Max is { } hi && lo > hi)
        {
            return new SchemaValidationError($"Field '{field.Name}' min must be less than or equal to max.");
        }

        var textual = field.Type == FieldType.Text;
        if ((field.MinLength is not null || field.MaxLength is not null || field.AllowedValues is not null) && !textual)
        {
            return new SchemaValidationError($"Field '{field.Name}' may only declare minLength/maxLength/allowedValues when its type is Text.");
        }
        if (field.MinLength is < 0)
        {
            return new SchemaValidationError($"Field '{field.Name}' minLength must be non-negative.");
        }
        if (field.MaxLength is < 0)
        {
            return new SchemaValidationError($"Field '{field.Name}' maxLength must be non-negative.");
        }
        if (field.MinLength is { } minLength && field.MaxLength is { } maxLength && minLength > maxLength)
        {
            return new SchemaValidationError($"Field '{field.Name}' minLength must be less than or equal to maxLength.");
        }
        if (field.AllowedValues is { } allowed)
        {
            if (allowed.Count == 0)
            {
                return new SchemaValidationError($"Field '{field.Name}' allowedValues must not be empty.");
            }
            for (var i = 0; i < allowed.Count; i++)
            {
                if (allowed[i] is null || allowed[i].Contains('\0'))
                {
                    return new SchemaValidationError($"Field '{field.Name}' allowedValues must not contain null or a NUL character.");
                }
            }
        }
        return null;
    }

    private static CoerceDefaultOutcome ParseBoolDefault(FieldDefinition field, string raw)
    {
        if (raw is "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
        {
            return new DefaultLiteral(1L);
        }
        if (raw is "0" || string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
        {
            return new DefaultLiteral(0L);
        }
        return new SchemaValidationError($"Field '{field.Name}' defaultValue must be true or false.");
    }

    private static string? CheckRange(FieldDefinition field, double value)
    {
        if (field.Min is { } min && value < min)
        {
            return $"Field '{field.Name}' must be greater than or equal to {FormatReal(min)}.";
        }
        if (field.Max is { } max && value > max)
        {
            return $"Field '{field.Name}' must be less than or equal to {FormatReal(max)}.";
        }
        return null;
    }

    private static string? CheckText(FieldDefinition field, string value)
    {
        var length = CountCharacters(value);
        if (field.MinLength is { } minLength && length < minLength)
        {
            return $"Field '{field.Name}' must be at least {minLength.ToString(CultureInfo.InvariantCulture)} characters long.";
        }
        if (field.MaxLength is { } maxLength && length > maxLength)
        {
            return $"Field '{field.Name}' must be at most {maxLength.ToString(CultureInfo.InvariantCulture)} characters long.";
        }
        if (field.AllowedValues is { Count: > 0 } allowed && !allowed.Contains(value, StringComparer.Ordinal))
        {
            return $"Field '{field.Name}' must be one of: {string.Join(", ", allowed)}.";
        }
        return null;
    }

    private static int CountCharacters(string value)
    {
        if (Ascii.IsValid(value))
        {
            return value.Length;
        }
        var count = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            count++;
        }
        return count;
    }

    private static SchemaValidationError? AppendColumn(StringBuilder sb, string ddl)
    {
        sb.Append(",\n  ").Append(ddl);
        return null;
    }

    private static SchemaValidationError? AssignExpression(string[] target, int index, string sql)
    {
        target[index] = sql;
        return null;
    }

    private static string FormatDefaultLiteral(object? value) => value switch
    {
        null => "NULL",
        long whole => whole.ToString(CultureInfo.InvariantCulture),
        double real => FormatReal(real),
        string text => SqlStringLiteral(text),
        _ => throw new UnreachableException(),
    };

    private static string FormatReal(double value) =>
        value.ToString("R", CultureInfo.InvariantCulture);

    private static string SqlStringLiteral(string value) =>
        $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
}
