using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal enum FtsTableMode
{
    None,
    Legacy,
    CompactContentless,
}

internal readonly struct CollectionStorageMetadata(
    FtsTableMode ftsMode,
    bool hasAutoCreatedAtIndex,
    bool hasDeclaredCreatedAtIndexInSchema,
    HashSet<string>? legacyJsonExpressionColumns) : IEquatable<CollectionStorageMetadata>
{
    public static readonly CollectionStorageMetadata LegacyDefault = new(
        FtsTableMode.Legacy,
        hasAutoCreatedAtIndex: true,
        hasDeclaredCreatedAtIndexInSchema: false,
        legacyJsonExpressionColumns: null);

    public FtsTableMode FtsMode { get; } = ftsMode;
    public bool HasAutoCreatedAtIndex { get; } = hasAutoCreatedAtIndex;
    public bool HasDeclaredCreatedAtIndexInSchema { get; } = hasDeclaredCreatedAtIndexInSchema;
    public HashSet<string>? LegacyJsonExpressionColumns { get; } = legacyJsonExpressionColumns;
    public bool HasCreatedAtIndex => HasAutoCreatedAtIndex || HasDeclaredCreatedAtIndexInSchema;

    public CollectionStorageMetadata WithSchema(CollectionDefinition schema) =>
        new(FtsMode, HasAutoCreatedAtIndex, CompiledCollectionStorage.HasDeclaredCreatedAtIndex(schema), LegacyJsonExpressionColumns);

    public bool Equals(CollectionStorageMetadata other) =>
        FtsMode == other.FtsMode
        && HasAutoCreatedAtIndex == other.HasAutoCreatedAtIndex
        && HasDeclaredCreatedAtIndexInSchema == other.HasDeclaredCreatedAtIndexInSchema
        && SameColumnSet(LegacyJsonExpressionColumns, other.LegacyJsonExpressionColumns);

    public override bool Equals(object? obj) => obj is CollectionStorageMetadata other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(FtsMode, HasAutoCreatedAtIndex, HasDeclaredCreatedAtIndexInSchema, LegacyJsonExpressionColumns?.Count ?? 0);

    private static bool SameColumnSet(HashSet<string>? left, HashSet<string>? right)
    {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }

        return leftCount == 0 || left!.SetEquals(right!);
    }
}

internal readonly record struct SchemaStorageObject(string Type, string Name, string TableName, string Sql);

internal readonly union InspectStorageOutcome(Dictionary<string, CollectionStorageMetadata>, StorageFailure);

internal static partial class CompiledCollectionStorage
{
    public const string InspectSql =
        "SELECT type, name, tbl_name, sql FROM sqlite_schema WHERE type IN ('table', 'index') AND sql IS NOT NULL;";

    [GeneratedRegex(@"json_valid\(\""(f_[a-z][a-z0-9_]*)\""\)", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyJsonValidCheckRegex();

    [GeneratedRegex(@"json_extract\(\s*""?(_data|_extra|f_[a-z][a-z0-9_]*)""?\s*,", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyJsonExtractRegex();

    [GeneratedRegex(@"\bON\s+(?:""[^""]+""|\S+)\s*\(\s*""?_created_at""?(?:\s|,|\))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingCreatedAtRegex();

    public static FtsTableMode ParseFtsTableMode(string? sql)
    {
        if (string.IsNullOrEmpty(sql) || !sql.Contains("USING fts5", StringComparison.OrdinalIgnoreCase))
        {
            return FtsTableMode.None;
        }

        if (sql.Contains("content=''", StringComparison.OrdinalIgnoreCase)
            || sql.Contains("content=\"\"", StringComparison.OrdinalIgnoreCase)
            || sql.Contains("contentless_delete", StringComparison.OrdinalIgnoreCase))
        {
            return FtsTableMode.CompactContentless;
        }

        return FtsTableMode.Legacy;
    }

    public static bool HasDeclaredCreatedAtIndex(CollectionDefinition schema)
    {
        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            if (schema.Indexes[i].Fields is ["createdAt", ..])
            {
                return true;
            }
        }

        return false;
    }

    public static async ValueTask<InspectStorageOutcome> InspectAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        IReadOnlyDictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (schemas.Count == 0)
        {
            return new Dictionary<string, CollectionStorageMetadata>(0, StringComparer.Ordinal);
        }

        var query = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            InspectSql,
            [],
            static reader => new SchemaStorageObject(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)),
            cancellationToken).ConfigureAwait(false);

        return query switch
        {
            IReadOnlyList<SchemaStorageObject> rows => BuildFromSchemaRows(schemas, rows),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public static Dictionary<string, CollectionStorageMetadata>? InspectRaw(
        sqlite3 db,
        IReadOnlyDictionary<string, CollectionDefinition> schemas)
    {
        if (schemas.Count == 0)
        {
            return new Dictionary<string, CollectionStorageMetadata>(0, StringComparer.Ordinal);
        }

        if (raw.sqlite3_prepare_v2(db, InspectSql, out var stmt) != raw.SQLITE_OK)
        {
            return null;
        }

        var rows = new List<SchemaStorageObject>(schemas.Count * 2);
        try
        {
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                rows.Add(new SchemaStorageObject(
                    raw.sqlite3_column_text(stmt, 0).utf8_to_string(),
                    raw.sqlite3_column_text(stmt, 1).utf8_to_string(),
                    raw.sqlite3_column_text(stmt, 2).utf8_to_string(),
                    raw.sqlite3_column_text(stmt, 3).utf8_to_string()));
            }

            if (rc != raw.SQLITE_DONE)
            {
                return null;
            }
        }
        finally
        {
            stmt.Dispose();
        }

        return BuildFromSchemaRows(schemas, rows);
    }

    public static Dictionary<string, CollectionStorageMetadata> BuildFromSchemaRows(
        IReadOnlyDictionary<string, CollectionDefinition> schemas,
        IReadOnlyList<SchemaStorageObject> rows)
    {
        var tableToCollection = new Dictionary<string, string>(schemas.Count, StringComparer.Ordinal);
        var ftsToCollection = new Dictionary<string, string>(schemas.Count, StringComparer.Ordinal);
        foreach (var name in schemas.Keys)
        {
            tableToCollection[Identifiers.CollectionTable(name)] = name;
            ftsToCollection[Identifiers.FtsTable(name)] = name;
        }

        var ftsModes = new Dictionary<string, FtsTableMode>(StringComparer.Ordinal);
        var autoCreatedAt = new HashSet<string>(StringComparer.Ordinal);
        var declaredCreatedAt = new HashSet<string>(StringComparer.Ordinal);
        var legacyCols = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Type == "table")
            {
                if (ftsToCollection.TryGetValue(row.Name, out var ftsCol))
                {
                    var mode = ParseFtsTableMode(row.Sql);
                    if (mode != FtsTableMode.None)
                    {
                        ftsModes[ftsCol] = mode;
                    }
                }
                else if (tableToCollection.TryGetValue(row.Name, out var tblCol)
                    && row.Sql.Contains("json_valid(", StringComparison.Ordinal))
                {
                    foreach (Match match in LegacyJsonValidCheckRegex().Matches(row.Sql))
                    {
                        var colName = match.Groups[1].Value;
                        if (!row.Sql.Contains($"typeof(\"{colName}\") = 'blob'", StringComparison.Ordinal))
                        {
                            if (!legacyCols.TryGetValue(tblCol, out var set))
                            {
                                set = new HashSet<string>(StringComparer.Ordinal);
                                legacyCols[tblCol] = set;
                            }

                            set.Add(colName);
                        }
                    }
                }

                continue;
            }

            if (row.Type != "index" || !tableToCollection.TryGetValue(row.TableName, out var col))
            {
                continue;
            }

            if (string.Equals(row.Name, $"{DefaultIndexes.NamePrefix}{col}.created", StringComparison.Ordinal))
            {
                autoCreatedAt.Add(col);
            }
            else if (LeadingCreatedAtRegex().IsMatch(row.Sql))
            {
                declaredCreatedAt.Add(col);
            }

            if (row.Sql.Contains("json_extract(", StringComparison.Ordinal))
            {
                foreach (Match match in LegacyJsonExtractRegex().Matches(row.Sql))
                {
                    if (!legacyCols.TryGetValue(col, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        legacyCols[col] = set;
                    }

                    set.Add(match.Groups[1].Value);
                }
            }
        }

        var result = new Dictionary<string, CollectionStorageMetadata>(schemas.Count, StringComparer.Ordinal);
        foreach (var name in schemas.Keys)
        {
            result[name] = new CollectionStorageMetadata(
                ftsModes.GetValueOrDefault(name, FtsTableMode.None),
                autoCreatedAt.Contains(name),
                declaredCreatedAt.Contains(name),
                legacyCols.GetValueOrDefault(name));
        }

        return result;
    }
}

internal sealed partial class CompiledCollection
{
    internal const int MaxSqlJsonObjectFields = 60;

    internal static bool CanSearchSchema(CollectionDefinition schema)
    {
        if (schema.Mode != CollectionMode.Schema)
        {
            return true;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Searchable)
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
            schemaless.Append("CASE WHEN json_valid(ts_json(t0._data)) AND json_type(ts_json(t0._data)) = 'object' THEN json(ts_json(t0._data)) ELSE json('{}') END)");
            return schemaless.ToString();
        }
        if (schema.Fields.Count > MaxSqlJsonObjectFields || hasRealFields) { return null; }
        var sb = new StringBuilder(256);
        AppendExportRowHeader(sb);
        AppendJsonObjectFieldsSql(sb, schema.Fields, quotedFieldColumns);
        sb.Append(')');
        if (schema.Mode == CollectionMode.Hybrid) { AppendExportExtraColumn(sb); }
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

    internal static void AppendExportTimestampSql(StringBuilder sb, string column) =>
        sb.Append("CASE WHEN substr(").Append(column).Append(", -1) <> 'Z' THEN ").Append(column)
          .Append(" WHEN instr(").Append(column).Append(", '.') = 0 THEN substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1) || '+00:00'")
          .Append(" ELSE rtrim(rtrim(substr(").Append(column).Append(", 1, length(").Append(column).Append(") - 1), '0'), '.') || '+00:00' END");

    internal static void AppendExportExtraColumn(StringBuilder sb) =>
        sb.Append(", CASE WHEN t0._extra = '{}' THEN NULL ELSE ts_json(t0._extra) END");

    internal static void AppendJsonObjectFieldsSql(StringBuilder sb, IReadOnlyList<FieldDefinition> fields, string[]? quotedFieldColumns)
    {
        if (fields.Count == 0) { sb.Append("json('{}')"); return; }
        sb.Append("json_object(");
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0) { sb.Append(", "); }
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
                sb.Append("CASE WHEN t0.").Append(quotedColumn).Append(" IS NULL THEN NULL WHEN json_valid(ts_json(t0.").Append(quotedColumn).Append(")) THEN json(ts_json(t0.").Append(quotedColumn).Append(")) ELSE ts_json(t0.").Append(quotedColumn).Append(") END");
                break;
            default:
                sb.Append("t0.").Append(quotedColumn);
                break;
        }
    }
}
