using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly record struct DefaultIndex(string Name, string TableName, string Sql, string Stat);

internal static class DefaultIndexes
{
    public const string NamePrefix = "ts_auto.";

    public const string ListSql = "SELECT name FROM sqlite_schema WHERE type = 'index' AND substr(name, 1, 8) = 'ts_auto.';";

    public const string StatTablePresentSql = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'sqlite_stat1';";

    public const string ListStatsSql = "SELECT idx FROM sqlite_stat1 WHERE substr(idx, 1, 8) = 'ts_auto.';";

    public const string EnsureStatTableSql = "ANALYZE sqlite_schema;";

    public const string WriteStatSql = "DELETE FROM sqlite_stat1 WHERE idx = @idx; INSERT INTO sqlite_stat1 (tbl, idx, stat) VALUES (@tbl, @idx, @stat);";

    public const string ReloadStatsSql = "ANALYZE sqlite_schema;";

    public const string ListSchemaObjectsSql = "SELECT type, name, tbl_name, sql FROM sqlite_schema WHERE type IN ('table', 'index') AND sql IS NOT NULL;";

    public const string ReadIndexSql = "SELECT sql FROM sqlite_schema WHERE type = 'index' AND name = @name;";

    public const string ScratchDatabase = ":memory:";

    private const string CreatedAtField = "createdAt";

    private const string IfNotExists = "IF NOT EXISTS ";

    private const string AssumedRows = "1048576";

    private const string RowsPerEqualKey = "20";

    private static readonly string[] IndexHeads = ["CREATE INDEX ", "CREATE UNIQUE INDEX "];

    public static List<DefaultIndex> For(CollectionDefinition schema)
    {
        var tableName = Identifiers.CollectionTable(schema.Name);
        var table = Identifiers.Quote(tableName);
        var indexes = new List<DefaultIndex>(schema.Fields.Count + 1);
        if (!LeadsDeclaredIndex(schema, CreatedAtField))
        {
            indexes.Add(Create($"{NamePrefix}{schema.Name}.created", tableName, table, "_created_at, id", $"{AssumedRows} {RowsPerEqualKey} 1"));
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field.Type != FieldType.Ref || field.Unique || LeadsDeclaredIndex(schema, field.Name))
            {
                continue;
            }

            indexes.Add(Create($"{NamePrefix}{schema.Name}.ref.{field.Name}", tableName, table, Identifiers.Quote(Identifiers.FieldColumn(field.Name)), $"{AssumedRows} {RowsPerEqualKey}"));
        }

        return indexes;
    }

    public static string DropSql(string name) => $"DROP INDEX IF EXISTS {Identifiers.Quote(name)};";

    public static bool SameIndexText(string stored, string compiled) =>
        string.Equals(CanonicalIndexText(stored), CanonicalIndexText(compiled), StringComparison.Ordinal);

    public static string DuplicateKeysSql(string tableName, IReadOnlyList<string> keys)
    {
        var table = Identifiers.Quote(tableName);
        var keyList = string.Join(", ", keys);
        var aliases = string.Join(", ", keys.Select(static (_, i) => $"k{i}"));
        var selected = string.Join(", ", keys.Select(static (key, i) => $"{key} AS k{i}"));
        var present = string.Join(" AND ", keys.Select(static key => $"{key} IS NOT NULL"));
        return $"WITH dup AS (SELECT e.id AS id, COALESCE(v.hlc, 0) AS hlc, COALESCE(v.origin_node, '') AS origin, {selected} " +
            $"FROM {table} e LEFT JOIN _ts_doc_versions v ON v.collection = @collection AND v.doc_id = e.id " +
            $"WHERE ({keyList}) IN (SELECT {keyList} FROM {table} e WHERE {present} GROUP BY {keyList} HAVING COUNT(*) > 1)) " +
            $"SELECT id, hlc, origin, DENSE_RANK() OVER (ORDER BY {aliases}) AS grp FROM dup ORDER BY grp, id;";
    }

    private static string CanonicalIndexText(string sql)
    {
        var text = sql.Trim().TrimEnd(';').TrimEnd();
        foreach (var head in IndexHeads)
        {
            if (text.StartsWith(head + IfNotExists, StringComparison.Ordinal))
            {
                return string.Concat(head, text.AsSpan(head.Length + IfNotExists.Length));
            }
        }

        return text;
    }

    public static string CountRowsSql(string tableName) => $"SELECT COUNT(*) FROM {Identifiers.Quote(tableName)};";

    private static DefaultIndex Create(string name, string tableName, string table, string columns, string stat) =>
        new(name, tableName, $"CREATE INDEX IF NOT EXISTS {Identifiers.Quote(name)} ON {table} ({columns});", stat);

    private static bool LeadsDeclaredIndex(CollectionDefinition schema, string field)
    {
        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            if (schema.Indexes[i].Fields is [var first, ..] && string.Equals(first, field, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
