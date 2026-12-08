using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal readonly record struct CascadeChildEdge(string ChildCollection, string SelectChildrenSql);

internal sealed class CompiledCollection
{
    public CollectionDefinition Schema { get; }

    public string QuotedTable { get; }

    public string QuotedFtsTable { get; }

    public Dictionary<string, FieldDefinition> FieldMap { get; }

    public Dictionary<string, int> FieldIndexMap { get; }

    public string[] QuotedFieldColumns { get; }

    public JsonEncodedText[] EncodedFieldNames { get; }

    public string[] ParamNames { get; }

    public object?[] DefaultValues { get; }

    public bool[] HasDefault { get; }

    public JsonElement[] DefaultElements { get; }

    public bool HasSearchableFields { get; }

    public bool HasRealFields { get; }

    public bool HasUniqueGroups { get; }

    public bool HasRefFields { get; }

    public string ReturningColumns { get; }

    public string InsertReturningPositionalSql { get; }

    public string UpdateReturningPositionalSql { get; }

    public string SelectColumnsT0 { get; }

    public int SelectColumnCount { get; }

    public string SelectByIdSql { get; }

    public string SelectByIdPositionalSql { get; }

    public string InsertReturningRowidSql { get; }

    public string InsertPositionalSql { get; }

    public string UpdateReturningRowidSql { get; }

    public string UpdatePositionalSql { get; }

    public string UpdateReturningRowidPositionalSql { get; }

    public string DeleteByIdSql { get; }

    public string DeleteByIdPositionalSql { get; }

    public string DeleteReturningRowidSql { get; }

    public string DeleteReturningRowidPositionalSql { get; }

    public string LookupRowidSql { get; }

    public string SelectCreatedAtPositionalSql { get; }

    public string SelectVersionAndRowidPositionalSql { get; }

    public string FtsDeleteRowidSql { get; }

    public string FtsDeletePositionalSql { get; }

    public string FtsUpsertSql { get; }

    public string FtsUpsertPositionalSql { get; }

    public string? ExportSelectSqlExpr { get; }

    public bool ExportHasExtraColumn { get; }

    public IReadOnlyList<CascadeChildEdge> CascadeChildren { get; }

    public bool HasCascadeChildren => CascadeChildren.Count > 0;

    public CompiledCollection(CollectionDefinition schema, IReadOnlyList<CascadeChildEdge> cascadeChildren)
    {
        Schema = schema;
        CascadeChildren = cascadeChildren;
        QuotedTable = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        QuotedFtsTable = Identifiers.Quote(Identifiers.FtsTable(schema.Name));

        var fieldCount = schema.Fields.Count;
        FieldMap = new Dictionary<string, FieldDefinition>(fieldCount, StringComparer.Ordinal);
        FieldIndexMap = new Dictionary<string, int>(fieldCount, StringComparer.Ordinal);
        QuotedFieldColumns = new string[fieldCount];
        EncodedFieldNames = new JsonEncodedText[fieldCount];
        ParamNames = new string[fieldCount];
        DefaultValues = new object?[fieldCount];
        HasDefault = new bool[fieldCount];
        DefaultElements = new JsonElement[fieldCount];

        var hasSearchable = schema.Mode != CollectionMode.Schema;
        for (var i = 0; i < fieldCount; i++)
        {
            var field = schema.Fields[i];
            FieldMap[field.Name] = field;
            FieldIndexMap[field.Name] = i;
            QuotedFieldColumns[i] = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
            EncodedFieldNames[i] = JsonEncodedText.Encode(field.Name);
            ParamNames[i] = $"@c{i}";
            if (field.Searchable)
            {
                hasSearchable = true;
            }

            if (field.DefaultValue is not null)
            {
                var coerced = SchemaCompiler.CoerceDefault(field);
                if (coerced is DefaultLiteral literal)
                {
                    HasDefault[i] = true;
                    DefaultValues[i] = literal.Value;
                    DefaultElements[i] = MaterializeDefaultElement(field.Type, literal.Value);
                }
            }
            else
            {
                DefaultElements[i] = EngineJson.NullElement;
            }
        }

        HasSearchableFields = hasSearchable;
        HasRealFields = ContainsRealField(schema.Fields);
        HasUniqueGroups = OpLogApplier.HasUniqueGroups(schema);
        HasRefFields = ContainsRefField(schema.Fields);
        SelectColumnsT0 = DocumentCodec.BuildSelectColumns(schema, "t0");
        ReturningColumns = DocumentCodec.BuildReturningColumns(schema);
        SelectColumnCount = DocumentCodec.SelectColumnCount(schema);
        SelectByIdSql = $"SELECT {SelectColumnsT0} FROM {QuotedTable} t0 WHERE t0.id = @id LIMIT 1;";
        SelectByIdPositionalSql = $"SELECT {SelectColumnsT0} FROM {QuotedTable} t0 WHERE t0.id = ?1 LIMIT 1;";
        InsertReturningRowidSql = BuildInsertSql(schema, QuotedTable, QuotedFieldColumns, ParamNames);
        InsertPositionalSql = BuildInsertPositionalSql(schema, QuotedTable, QuotedFieldColumns);
        InsertReturningPositionalSql = InsertPositionalSql[..^1] + $" RETURNING {ReturningColumns}, rowid;";
        UpdateReturningRowidSql = BuildUpdateSql(schema, QuotedTable, QuotedFieldColumns, ParamNames);
        UpdatePositionalSql = BuildUpdatePositionalSql(schema, QuotedTable, QuotedFieldColumns);
        UpdateReturningRowidPositionalSql = UpdatePositionalSql[..^1] + " RETURNING rowid;";
        UpdateReturningPositionalSql = UpdatePositionalSql[..^1] + $" RETURNING {ReturningColumns}, rowid;";
        DeleteByIdSql = $"DELETE FROM {QuotedTable} WHERE id = @id;";
        DeleteByIdPositionalSql = $"DELETE FROM {QuotedTable} WHERE id = ?1;";
        DeleteReturningRowidSql = $"DELETE FROM {QuotedTable} WHERE id = @id RETURNING rowid;";
        DeleteReturningRowidPositionalSql = $"DELETE FROM {QuotedTable} WHERE id = ?1 RETURNING rowid;";
        LookupRowidSql = $"SELECT rowid FROM {QuotedTable} WHERE id = @id LIMIT 1;";
        SelectCreatedAtPositionalSql = $"SELECT _created_at, rowid FROM {QuotedTable} WHERE id = ?1 LIMIT 1;";
        SelectVersionAndRowidPositionalSql = $"SELECT _updated_at, rowid FROM {QuotedTable} WHERE id = ?1 LIMIT 1;";
        FtsDeleteRowidSql = $"DELETE FROM {QuotedFtsTable} WHERE rowid = @rowid;";
        FtsDeletePositionalSql = $"DELETE FROM {QuotedFtsTable} WHERE rowid = ?1;";
        FtsUpsertSql = $"INSERT OR REPLACE INTO {QuotedFtsTable} (rowid, doc_id, content) VALUES (@rowid, @id, @content);";
        FtsUpsertPositionalSql = $"INSERT OR REPLACE INTO {QuotedFtsTable} (rowid, doc_id, content) VALUES (?1, ?2, ?3);";
        ExportSelectSqlExpr = BuildExportSelectSqlExpr(schema, QuotedFieldColumns, HasRealFields);
        ExportHasExtraColumn = schema.Mode == CollectionMode.Hybrid;
    }

    internal const int MaxSqlJsonObjectFields = 60;

    internal static bool ContainsRealField(IReadOnlyList<FieldDefinition> fields)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (fields[i].Type == FieldType.Real)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ContainsRefField(IReadOnlyList<FieldDefinition> fields)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (fields[i].Type == FieldType.Ref)
            {
                return true;
            }
        }

        return false;
    }

    internal static string? BuildExportSelectSqlExpr(CollectionDefinition schema, string[] quotedFieldColumns, bool hasRealFields)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            var schemaless = new StringBuilder(256);
            AppendExportRowHeader(schemaless);
            schemaless.Append("CASE WHEN json_valid(t0._data) AND json_type(t0._data) = 'object' THEN json(t0._data) ELSE json('{}') END)");
            return schemaless.ToString();
        }

        if (schema.Fields.Count > MaxSqlJsonObjectFields || hasRealFields)
        {
            return null;
        }

        var sb = new StringBuilder(256);
        AppendExportRowHeader(sb);
        AppendJsonObjectFieldsSql(sb, schema.Fields, quotedFieldColumns);
        sb.Append(')');
        if (schema.Mode == CollectionMode.Hybrid)
        {
            AppendExportExtraColumn(sb);
        }

        return sb.ToString();
    }

    internal static void AppendExportRowHeader(StringBuilder sb)
    {
        sb.Append("json_object('id', t0.id, 'createdAt', ");
        AppendExportTimestampSql(sb, "t0._created_at");
        sb.Append(", 'updatedAt', ");
        AppendExportTimestampSql(sb, "t0._updated_at");
        sb.Append(", 'data', ");
    }

    internal static void AppendExportTimestampSql(StringBuilder sb, string column)
    {
        sb.Append("CASE WHEN substr(").Append(column).Append(", -1) <> 'Z' THEN ").Append(column)
          .Append(" WHEN instr(").Append(column).Append(", '.') = 0 THEN substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1) || '+00:00'")
          .Append(" ELSE rtrim(rtrim(substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1), '0'), '.') || '+00:00' END");
    }

    internal static void AppendExportExtraColumn(StringBuilder sb) =>
        sb.Append(", CASE WHEN t0._extra = '{}' THEN NULL ELSE t0._extra END");

    internal static void AppendJsonObjectFieldsSql(StringBuilder sb, IReadOnlyList<FieldDefinition> fields, string[]? quotedFieldColumns)
    {
        if (fields.Count == 0)
        {
            sb.Append("json('{}')");
            return;
        }

        sb.Append("json_object(");
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            var field = fields[i];
            var col = quotedFieldColumns is not null ? quotedFieldColumns[i] : Identifiers.Quote(Identifiers.FieldColumn(field.Name));
            sb.Append('\'').Append(field.Name).Append("', ");
            AppendFieldJsonExpr(sb, field.Type, col);
        }
        sb.Append(')');
    }

    internal static void AppendFieldJsonExpr(StringBuilder sb, FieldType type, string quotedColumn)
    {
        switch (type)
        {
            case FieldType.Bool:
                sb.Append("CASE WHEN t0.").Append(quotedColumn).Append(" IS NULL THEN NULL WHEN t0.").Append(quotedColumn).Append(" != 0 THEN json('true') ELSE json('false') END");
                break;
            case FieldType.Json:
                sb.Append("CASE WHEN t0.").Append(quotedColumn).Append(" IS NULL THEN NULL WHEN json_valid(t0.").Append(quotedColumn).Append(") THEN json(t0.").Append(quotedColumn).Append(") ELSE t0.").Append(quotedColumn).Append(" END");
                break;
            default:
                sb.Append("t0.").Append(quotedColumn);
                break;
        }
    }

    private static JsonElement MaterializeDefaultElement(FieldType type, object? value)
    {
        if (value is null)
        {
            return EngineJson.NullElement;
        }

        if (type == FieldType.Bool)
        {
            return value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
        }

        if (type == FieldType.Json && value is string raw)
        {
            return EngineJson.ParseElement(raw) switch
            {
                JsonElement elem => EngineJson.CloneNormalized(elem),
                JsonParseFailed => EngineJson.ToElement(raw),
            };
        }

        return EngineJson.ToElement(value);
    }

    private static string BuildInsertSql(
        CollectionDefinition schema,
        string quotedTable,
        string[] quotedFieldColumns,
        string[] paramNames)
    {
        var cols = new StringBuilder("id, _created_at, _updated_at");
        var vals = new StringBuilder("@id, @created, @updated");
        if (schema.Mode == CollectionMode.Schemaless)
        {
            cols.Append(", _data");
            vals.Append(", @data");
        }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++)
            {
                cols.Append(", ").Append(quotedFieldColumns[i]);
                vals.Append(", ").Append(paramNames[i]);
            }

            if (schema.Mode == CollectionMode.Hybrid)
            {
                cols.Append(", _extra");
                vals.Append(", @extra");
            }
        }

        return $"INSERT INTO {quotedTable} ({cols}) VALUES ({vals}) RETURNING rowid;";
    }

    private static string BuildUpdateSql(
        CollectionDefinition schema,
        string quotedTable,
        string[] quotedFieldColumns,
        string[] paramNames)
    {
        var sets = new StringBuilder("_updated_at = @updated");
        if (schema.Mode == CollectionMode.Schemaless)
        {
            sets.Append(", _data = @data");
        }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++)
            {
                sets.Append(", ").Append(quotedFieldColumns[i]).Append(" = ").Append(paramNames[i]);
            }

            if (schema.Mode == CollectionMode.Hybrid)
            {
                sets.Append(", _extra = @extra");
            }
        }

        return $"UPDATE {quotedTable} SET {sets} WHERE id = @id RETURNING rowid;";
    }

    private static string BuildInsertPositionalSql(
        CollectionDefinition schema,
        string quotedTable,
        string[] quotedFieldColumns)
    {
        var cols = new StringBuilder("id, _created_at, _updated_at");
        var vals = new StringBuilder("?1, ?2, ?3");
        var nextParam = 4;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            cols.Append(", _data");
            vals.Append(", ?4");
        }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++)
            {
                cols.Append(", ").Append(quotedFieldColumns[i]);
                vals.Append(", ?").Append(nextParam++);
            }

            if (schema.Mode == CollectionMode.Hybrid)
            {
                cols.Append(", _extra");
                vals.Append(", ?").Append(nextParam);
            }
        }

        return $"INSERT INTO {quotedTable} ({cols}) VALUES ({vals});";
    }

    private static string BuildUpdatePositionalSql(
        CollectionDefinition schema,
        string quotedTable,
        string[] quotedFieldColumns)
    {
        var sets = new StringBuilder("_updated_at = ?2");
        var nextParam = 3;
        if (schema.Mode == CollectionMode.Schemaless)
        {
            sets.Append(", _data = ?3");
        }
        else
        {
            for (var i = 0; i < quotedFieldColumns.Length; i++)
            {
                sets.Append(", ").Append(quotedFieldColumns[i]).Append(" = ?").Append(nextParam++);
            }

            if (schema.Mode == CollectionMode.Hybrid)
            {
                sets.Append(", _extra = ?").Append(nextParam);
            }
        }

        return $"UPDATE {quotedTable} SET {sets} WHERE id = ?1;";
    }
}

internal sealed class CompiledSchemaCatalog
{
    public Dictionary<string, CollectionDefinition> Schemas { get; }

    public Dictionary<string, CompiledCollection> Collections { get; }

    private CompiledSchemaCatalog(
        Dictionary<string, CollectionDefinition> schemas,
        Dictionary<string, CompiledCollection> collections)
    {
        Schemas = schemas;
        Collections = collections;
    }

    public bool TryGetCollection(string name, [NotNullWhen(true)] out CompiledCollection? collection) =>
        Collections.TryGetValue(name, out collection);

    public static CompiledSchemaCatalog Build(Dictionary<string, CollectionDefinition> schemas)
    {
        var cascades = new Dictionary<string, List<CascadeChildEdge>>(StringComparer.Ordinal);
        foreach (var child in schemas.Values)
        {
            for (var i = 0; i < child.Fields.Count; i++)
            {
                var field = child.Fields[i];
                if (field.Type != FieldType.Ref
                    || field.OnDelete != OnDeleteAction.Cascade
                    || field.RefCollection is not { } parentName)
                {
                    continue;
                }

                if (!cascades.TryGetValue(parentName, out var list))
                {
                    list = [];
                    cascades[parentName] = list;
                }

                var childTable = Identifiers.Quote(Identifiers.CollectionTable(child.Name));
                var childColumn = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
                list.Add(new CascadeChildEdge(child.Name, $"SELECT id FROM {childTable} WHERE {childColumn} = @parent;"));
            }
        }

        var compiled = new Dictionary<string, CompiledCollection>(schemas.Count, StringComparer.Ordinal);
        foreach (var kvp in schemas)
        {
            IReadOnlyList<CascadeChildEdge> edges = cascades.TryGetValue(kvp.Key, out var list) ? list : [];
            compiled[kvp.Key] = new CompiledCollection(kvp.Value, edges);
        }

        return new CompiledSchemaCatalog(schemas, compiled);
    }
}
