using System.Diagnostics;
using System.Globalization;
using System.Text;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class SchemaCompiler
{
    public static BuildDdlOutcome BuildCreateTableSql(CollectionDefinition schema, bool compact = false)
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
                var column = BuildColumnDdl(schema.Fields[i], includeUnique: true, compact: compact);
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

    public static BuildDdlOutcome BuildAddColumnSql(string collectionName, FieldDefinition field, bool compact = false)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var column = BuildColumnDdl(field, includeUnique: false, compact: compact);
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

    public static string BuildHybridBackfillTypeCheckSql(string collectionName, FieldDefinition field, bool compact = false)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var extraExpr = compact ? "ts_json(_extra)" : "_extra";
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
            FieldType.Whole => $" OR typeof(json_extract({extraExpr}, @path)) NOT IN ('null', 'integer')",
            FieldType.Text or FieldType.Ref => $" OR instr(json_extract({extraExpr}, @path), char(0)) > 0",
            _ => string.Empty,
        };
        return $"SELECT COUNT(*) FROM {table} WHERE json_type({extraExpr}, @path) NOT IN ('null', {allowed}){storageCheck};";
    }

    public static string BuildHybridBackfillSql(string collectionName, FieldDefinition field, bool compact = false)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
        var col = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
        var extraExpr = compact ? "ts_json(_extra)" : "_extra";
        var source = field.Type == FieldType.Json ? $"({extraExpr} -> @path)" : $"json_extract({extraExpr}, @path)";
        var nullValue = field.Required ? col : "NULL";
        return $"UPDATE {table} SET {col} = CASE WHEN json_type({extraExpr}, @path) = 'null' THEN {nullValue} ELSE {source} END, _extra = json_remove({extraExpr}, @path) WHERE json_type({extraExpr}, @path) IS NOT NULL;";
    }

    public static bool IsRedundantDeclaredIndex(CollectionDefinition schema, IndexDefinition candidate)
    {
        if (candidate.Fields is [var only]
            && schema.Fields.Any(field => field.Unique && string.Equals(field.Name, only, StringComparison.Ordinal)))
        {
            return true;
        }

        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            var earlier = schema.Indexes[i];
            if (ReferenceEquals(earlier, candidate) || string.Equals(earlier.Name, candidate.Name, StringComparison.Ordinal))
            {
                return false;
            }

            if ((!candidate.Unique || earlier.Unique) && SameIndexFields(earlier.Fields, candidate.Fields))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameIndexFields(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public static BuildDdlOutcome BuildCreateIndexSql(CollectionDefinition schema, IndexDefinition index, bool compact = false)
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
            var resolved = ResolveIndexExpression(schema, index.Fields[i], compact);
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

    public static string BuildCreateFtsSql(string collectionName) =>
        BuildCreateFtsSql(collectionName, compact: true);

    public static string BuildCreateFtsSql(string collectionName, bool compact)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collectionName));
        return compact
            ? $"CREATE VIRTUAL TABLE IF NOT EXISTS {fts} USING fts5(content, content='', contentless_delete=1);\n{BuildFtsAutoMergeSql(collectionName)}"
            : $"CREATE VIRTUAL TABLE IF NOT EXISTS {fts} USING fts5(doc_id UNINDEXED, content);";
    }

    public static string BuildFtsAutoMergeSql(string collectionName, int automerge = 8)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collectionName));
        return $"INSERT INTO {fts}({fts}, rank) VALUES('automerge', {automerge.ToString(CultureInfo.InvariantCulture)});";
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

    public static BuildDdlOutcome BuildColumnDdl(FieldDefinition field, bool includeUnique = true, bool compact = false)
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

        if (field.Type == FieldType.Json && compact)
        {
            sb.Append(" CHECK (").Append(col).Append(" IS NULL OR typeof(").Append(col).Append(") = 'blob' OR json_valid(").Append(col).Append("))");
        }
        else
        {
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

    public static ResolveFieldOutcome ResolveIndexExpression(CollectionDefinition schema, string fieldPath, bool compact) =>
        ResolveFieldExpression(schema, fieldPath, string.Empty, wrapJson: compact);

    public static ResolveFieldOutcome ResolveFieldExpression(CollectionDefinition schema, string fieldPath, string alias) =>
        ResolveFieldExpression(schema, fieldPath, alias, wrapJson: false);

    public static ResolveFieldOutcome ResolveFieldExpression(CollectionDefinition schema, string fieldPath, string alias, bool wrapJson)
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
            var dataExpr = wrapJson ? $"ts_json({prefix}_data)" : $"{prefix}_data";
            return new FieldExpression($"json_extract({dataExpr}, '$.{fieldPath}')");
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
            if (field.Type != FieldType.Json)
            {
                return new FieldPathError($"Field '{rootField}' of type {field.Type} does not support nested paths.");
            }

            var jsonExpr = wrapJson ? $"ts_json({col})" : col;
            return new FieldExpression($"json_extract({jsonExpr}, '$.{restPath}')");
        }

        if (schema.Mode == CollectionMode.Schema)
        {
            return new FieldPathError($"Unknown field '{rootField}' on strict Schema collection '{schema.Name}'.");
        }

        var extraExpr = wrapJson ? $"ts_json({prefix}_extra)" : $"{prefix}_extra";
        return new FieldExpression($"json_extract({extraExpr}, '$.{fieldPath}')");
    }
}
