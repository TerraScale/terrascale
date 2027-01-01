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

internal static class SchemaCompiler
{
    public const string BootstrapSql = """
        CREATE TABLE IF NOT EXISTS _ts_collections (
            name TEXT PRIMARY KEY,
            definition TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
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

    public static BuildDdlOutcome BuildCreateTableSql(CollectionDefinition schema)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(table).Append(" (\n");
        sb.Append("  id TEXT PRIMARY KEY,\n");
        sb.Append("  _created_at TEXT NOT NULL,\n");
        sb.Append("  _updated_at TEXT NOT NULL");

        if (schema.Mode == CollectionMode.Schemaless)
        {
            sb.Append(",\n  _data TEXT NOT NULL DEFAULT '{}'");
        }
        else
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var column = BuildColumnDdl(schema.Fields[i]);
                var error = column switch
                {
                    DdlSql ddl => AppendColumn(sb, ddl.Sql),
                    SchemaValidationError err => err,
                };
                if (error is { } failed)
                {
                    return failed;
                }
            }
            if (schema.Mode == CollectionMode.Hybrid)
            {
                sb.Append(",\n  _extra TEXT NOT NULL DEFAULT '{}'");
            }
        }

        sb.Append("\n);");
        return new DdlSql(sb.ToString());
    }

    internal static string AdvanceSetNullVersionSql(string table, string column) =>
        $"UPDATE {table} SET _updated_at = strftime('%Y-%m-%dT%H:%M:%f0000Z', substr(_updated_at, 1, 23), '+0.001 seconds') WHERE {column}";

    public static BuildDdlOutcome BuildAddColumnSql(string collectionName, FieldDefinition field)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var column = BuildColumnDdl(field, includeUnique: false);
        return column switch
        {
            DdlSql ddl => new DdlSql($"ALTER TABLE {table} ADD COLUMN {ddl.Sql};"),
            SchemaValidationError err => err,
        };
    }

    public static string BuildUniqueFieldIndexSql(string collectionName, FieldDefinition field)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var idxName = Identifiers.Quote(Identifiers.UniqueFieldIndexName(collectionName, field.Name));
        var col = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
        return $"CREATE UNIQUE INDEX {idxName} ON {table} ({col});";
    }

    public static string BuildHybridBackfillTypeCheckSql(string collectionName, FieldDefinition field)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var allowed = field.Type switch
        {
            FieldType.Text or FieldType.DateTime or FieldType.Ref => "'text'",
            FieldType.Whole => "'integer'",
            FieldType.Real => "'integer', 'real'",
            FieldType.Bool => "'true', 'false'",
            FieldType.Json => "'text', 'integer', 'real', 'true', 'false', 'object', 'array'",
            _ => throw new UnreachableException(),
        };
        var storageCheck = field.Type switch
        {
            FieldType.Whole => " OR typeof(json_extract(_extra, @path)) NOT IN ('null', 'integer')",
            FieldType.Text or FieldType.Ref => " OR instr(json_extract(_extra, @path), char(0)) > 0",
            _ => string.Empty,
        };
        return $"SELECT COUNT(*) FROM {table} WHERE json_type(_extra, @path) NOT IN ('null', {allowed}){storageCheck};";
    }

    public static string BuildHybridBackfillSql(string collectionName, FieldDefinition field)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var col = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
        var source = field.Type == FieldType.Json ? "(_extra -> @path)" : "json_extract(_extra, @path)";
        var nullValue = field.Required ? col : "NULL";
        return $"UPDATE {table} SET {col} = CASE WHEN json_type(_extra, @path) = 'null' THEN {nullValue} ELSE {source} END, _extra = json_remove(_extra, @path) WHERE json_type(_extra, @path) IS NOT NULL;";
    }

    public static BuildDdlOutcome BuildCreateIndexSql(CollectionDefinition schema, IndexDefinition index)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var idxName = Identifiers.Quote(Identifiers.IndexName(schema.Name, index.Name));
        var unique = index.Unique ? "UNIQUE " : string.Empty;
        var hasId = false;
        var expressions = new string[index.Fields.Count];
        for (var i = 0; i < index.Fields.Count; i++)
        {
            if (string.Equals(index.Fields[i], "id", StringComparison.Ordinal))
            {
                hasId = true;
            }
            var resolved = ResolveFieldExpression(schema, index.Fields[i], string.Empty);
            var error = resolved switch
            {
                FieldExpression expr => AssignExpression(expressions, i, expr.Sql),
                FieldPathError err => new SchemaValidationError($"Index '{index.Name}': {err.Message}"),
            };
            if (error is { } failed)
            {
                return failed;
            }
        }
        var cols = !index.Unique && !hasId
            ? $"{string.Join(", ", expressions)}, id"
            : string.Join(", ", expressions);
        return new DdlSql($"CREATE {unique}INDEX {idxName} ON {table} ({cols});");
    }

    public static string BuildDropIndexSql(string collectionName, string indexName)
    {
        var idxName = Identifiers.Quote(Identifiers.IndexName(collectionName, indexName));
        return $"DROP INDEX IF EXISTS {idxName};";
    }

    public static string BuildCreateFtsSql(string collectionName)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collectionName));
        return $"CREATE VIRTUAL TABLE IF NOT EXISTS {fts} USING fts5(doc_id UNINDEXED, content, content='', contentless_delete=1);";
    }

    public static string BuildDropTableSql(string collectionName)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        return $"DROP TABLE IF EXISTS {table};";
    }

    public static string BuildDropFtsSql(string collectionName)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collectionName));
        return $"DROP TABLE IF EXISTS {fts};";
    }

    public static BuildDdlOutcome BuildColumnDdl(FieldDefinition field, bool includeUnique = true)
    {
        var col = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
        var sqlType = field.Type switch
        {
            FieldType.Text => "TEXT",
            FieldType.Whole => "INTEGER",
            FieldType.Real => "REAL",
            FieldType.Bool => "INTEGER",
            FieldType.DateTime => "TEXT",
            FieldType.Json => "TEXT",
            FieldType.Ref => "TEXT",
            _ => throw new UnreachableException(),
        };

        var sb = new StringBuilder();
        sb.Append(col).Append(' ').Append(sqlType);
        if (field.Required)
        {
            sb.Append(" NOT NULL");
        }
        if (field.Unique && includeUnique)
        {
            sb.Append(" UNIQUE");
        }

        var checks = new List<string>();
        if (field.Type == FieldType.Bool)
        {
            checks.Add($"{col} IN (0, 1)");
        }
        if (field.Type == FieldType.Json)
        {
            checks.Add($"json_valid({col})");
        }
        if (field.Type is FieldType.Whole or FieldType.Real)
        {
            if (field.Min is { } min)
            {
                checks.Add($"{col} >= {FormatReal(min)}");
            }
            if (field.Max is { } max)
            {
                checks.Add($"{col} <= {FormatReal(max)}");
            }
        }
        if (field.Type == FieldType.Text)
        {
            if (field.MinLength is { } minLength)
            {
                checks.Add($"length({col}) >= {minLength.ToString(CultureInfo.InvariantCulture)}");
            }
            if (field.MaxLength is { } maxLength)
            {
                checks.Add($"length({col}) <= {maxLength.ToString(CultureInfo.InvariantCulture)}");
            }
            if (field.AllowedValues is { Count: > 0 } allowed)
            {
                var literals = new string[allowed.Count];
                for (var i = 0; i < allowed.Count; i++)
                {
                    literals[i] = SqlStringLiteral(allowed[i]);
                }
                checks.Add($"{col} IN ({string.Join(", ", literals)})");
            }
        }
        if (checks.Count > 0)
        {
            sb.Append(" CHECK (").Append(col).Append(" IS NULL OR (").Append(string.Join(" AND ", checks)).Append("))");
        }

        if (field.Type == FieldType.Ref && field.RefCollection is not null)
        {
            var refTable = Identifiers.Quote(Identifiers.CollectionTable(field.RefCollection));
            var onDelete = field.OnDelete switch
            {
                OnDeleteAction.Restrict => "RESTRICT",
                OnDeleteAction.Cascade => "CASCADE",
                OnDeleteAction.SetNull => "SET NULL",
                _ => throw new UnreachableException(),
            };
            sb.Append(" REFERENCES ").Append(refTable).Append("(id) ON DELETE ").Append(onDelete);
        }

        if (field.DefaultValue is null)
        {
            return new DdlSql(sb.ToString());
        }
        var coerced = CoerceDefault(field);
        return coerced switch
        {
            DefaultLiteral literal => new DdlSql(sb.Append(" DEFAULT ").Append(FormatDefaultLiteral(literal.Value)).ToString()),
            SchemaValidationError err => err,
        };
    }

    public static ResolveFieldOutcome ResolveFieldExpression(CollectionDefinition schema, string fieldPath, string alias)
    {
        if (!Identifiers.IsValidFieldPath(fieldPath))
        {
            return new FieldPathError($"Field '{fieldPath}' is invalid.");
        }

        var prefix = string.IsNullOrEmpty(alias) ? string.Empty : $"{alias}.";
        var dotIndex = fieldPath.IndexOf('.', StringComparison.Ordinal);
        var rootField = dotIndex >= 0 ? fieldPath[..dotIndex] : fieldPath;
        var restPath = dotIndex >= 0 ? fieldPath[(dotIndex + 1)..] : null;

        var systemColumn = rootField switch
        {
            "id" => "id",
            "createdAt" => "_created_at",
            "updatedAt" => "_updated_at",
            _ => null,
        };
        if (systemColumn is not null)
        {
            return restPath is null
                ? new FieldExpression($"{prefix}{systemColumn}")
                : new FieldPathError($"Field '{rootField}' does not support nested paths.");
        }

        if (schema.Mode == CollectionMode.Schemaless)
        {
            return new FieldExpression($"json_extract({prefix}_data, '$.{fieldPath}')");
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field.Name != rootField)
            {
                continue;
            }
            var col = $"{prefix}{Identifiers.Quote(Identifiers.FieldColumn(field.Name))}";
            if (restPath is null)
            {
                return new FieldExpression(col);
            }
            return field.Type == FieldType.Json
                ? new FieldExpression($"json_extract({col}, '$.{restPath}')")
                : new FieldPathError($"Field '{rootField}' of type {field.Type} does not support nested paths.");
        }

        return schema.Mode == CollectionMode.Schema
            ? new FieldPathError($"Unknown field '{rootField}' on strict Schema collection '{schema.Name}'.")
            : new FieldExpression($"json_extract({prefix}_extra, '$.{fieldPath}')");
    }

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
