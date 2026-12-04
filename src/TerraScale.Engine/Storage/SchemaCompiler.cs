using System.Diagnostics;
using System.Text;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct SchemaValidationError(string Message);

public readonly union ValidateSchemaOutcome(CollectionDefinition, SchemaValidationError);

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

    public static ValidateSchemaOutcome Validate(
        CreateCollectionRequest request,
        IReadOnlyDictionary<string, CollectionDefinition> existingCollections)
    {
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
        }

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
            if (idx.Fields.Count == 0)
            {
                return new SchemaValidationError($"Index '{idx.Name}' must include at least one field.");
            }
            for (var j = 0; j < idx.Fields.Count; j++)
            {
                var fieldPath = idx.Fields[j];
                if (!Identifiers.IsValidFieldPath(fieldPath))
                {
                    return new SchemaValidationError($"Index '{idx.Name}' has invalid field '{fieldPath}'.");
                }
                if (request.Mode == CollectionMode.Schema && fieldPath != "id" && !seenFields.Contains(fieldPath))
                {
                    return new SchemaValidationError($"Index '{idx.Name}' references unknown field '{fieldPath}' on strict Schema collection.");
                }
            }
        }

        var seenRelations = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < relations.Count; i++)
        {
            var rel = relations[i];
            if (!Identifiers.IsValidName(rel.Name))
            {
                return new SchemaValidationError($"Relation name '{rel.Name}' is invalid.");
            }
            if (!seenRelations.Add(rel.Name))
            {
                return new SchemaValidationError($"Duplicate relation '{rel.Name}'.");
            }
            if (!Identifiers.IsValidName(rel.TargetCollection))
            {
                return new SchemaValidationError($"Relation '{rel.Name}' has invalid targetCollection.");
            }
            if (!Identifiers.IsValidFieldPath(rel.LocalField) || !Identifiers.IsValidFieldPath(rel.TargetField))
            {
                return new SchemaValidationError($"Relation '{rel.Name}' has invalid localField or targetField.");
            }
        }

        return new CollectionDefinition(request.Name, request.Mode, fields, indexes, relations);
    }

    public static string BuildCreateTableSql(CollectionDefinition schema)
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
                sb.Append(",\n  ").Append(BuildColumnDdl(schema.Fields[i]));
            }
            if (schema.Mode == CollectionMode.Hybrid)
            {
                sb.Append(",\n  _extra TEXT NOT NULL DEFAULT '{}'");
            }
        }

        sb.Append("\n);");
        return sb.ToString();
    }

    public static string BuildAddColumnSql(string collectionName, FieldDefinition field)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        return $"ALTER TABLE {table} ADD COLUMN {BuildColumnDdl(field)};";
    }

    public static string BuildCreateIndexSql(CollectionDefinition schema, IndexDefinition index)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var idxName = Identifiers.Quote(Identifiers.IndexName(schema.Name, index.Name));
        var unique = index.Unique ? "UNIQUE " : string.Empty;
        var expressions = new string[index.Fields.Count];
        for (var i = 0; i < index.Fields.Count; i++)
        {
            expressions[i] = ResolveIndexExpression(schema, index.Fields[i]);
        }
        return $"CREATE {unique}INDEX IF NOT EXISTS {idxName} ON {table} ({string.Join(", ", expressions)});";
    }

    public static string BuildDropIndexSql(string collectionName, string indexName)
    {
        var idxName = Identifiers.Quote(Identifiers.IndexName(collectionName, indexName));
        return $"DROP INDEX IF EXISTS {idxName};";
    }

    public static string BuildCreateFtsSql(string collectionName)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collectionName));
        return $"CREATE VIRTUAL TABLE IF NOT EXISTS {fts} USING fts5(doc_id UNINDEXED, content);";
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

    public static string BuildColumnDdl(FieldDefinition field)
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
        if (field.Unique)
        {
            sb.Append(" UNIQUE");
        }
        if (field.Type == FieldType.Bool)
        {
            sb.Append(" CHECK (").Append(col).Append(" IS NULL OR ").Append(col).Append(" IN (0, 1))");
        }
        if (field.DefaultValue is not null)
        {
            var escaped = field.DefaultValue.Replace("'", "''", StringComparison.Ordinal);
            sb.Append(" DEFAULT '").Append(escaped).Append('\'');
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
        return sb.ToString();
    }

    public static string ResolveFieldExpression(CollectionDefinition schema, string fieldPath, string alias)
    {
        var prefix = string.IsNullOrEmpty(alias) ? string.Empty : $"{alias}.";
        if (fieldPath == "id")
        {
            return $"{prefix}id";
        }
        if (fieldPath == "createdAt")
        {
            return $"{prefix}_created_at";
        }
        if (fieldPath == "updatedAt")
        {
            return $"{prefix}_updated_at";
        }

        var dotIndex = fieldPath.IndexOf('.', StringComparison.Ordinal);
        var rootField = dotIndex >= 0 ? fieldPath[..dotIndex] : fieldPath;
        var restPath = dotIndex >= 0 ? fieldPath[(dotIndex + 1)..] : null;

        if (schema.Mode != CollectionMode.Schemaless)
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var field = schema.Fields[i];
                if (field.Name == rootField)
                {
                    var col = $"{prefix}{Identifiers.Quote(Identifiers.FieldColumn(field.Name))}";
                    if (restPath is null)
                    {
                        return col;
                    }
                    return $"json_extract({col}, '$.{restPath}')";
                }
            }
        }

        var jsonCol = schema.Mode == CollectionMode.Schemaless ? $"{prefix}_data" : $"{prefix}_extra";
        return $"json_extract({jsonCol}, '$.{fieldPath}')";
    }

    private static string ResolveIndexExpression(CollectionDefinition schema, string fieldPath)
    {
        if (fieldPath == "id")
        {
            return "id";
        }
        if (fieldPath == "createdAt")
        {
            return "_created_at";
        }
        if (fieldPath == "updatedAt")
        {
            return "_updated_at";
        }
        if (schema.Mode != CollectionMode.Schemaless && !fieldPath.Contains('.', StringComparison.Ordinal))
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                if (schema.Fields[i].Name == fieldPath)
                {
                    return Identifiers.Quote(Identifiers.FieldColumn(fieldPath));
                }
            }
        }
        var jsonCol = schema.Mode == CollectionMode.Schemaless ? "_data" : "_extra";
        return $"json_extract({jsonCol}, '$.{fieldPath}')";
    }
}
