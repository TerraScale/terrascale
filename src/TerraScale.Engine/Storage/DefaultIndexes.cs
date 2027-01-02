using System.Text.RegularExpressions;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly record struct DefaultIndex(string Name, string TableName, string Sql, string Stat);

internal static partial class DefaultIndexes
{
    public const string NamePrefix = "ts_auto.";

    public const string ListSql = "SELECT name FROM sqlite_schema WHERE type = 'index' AND substr(name, 1, 8) = 'ts_auto.';";

    public const string StatTablePresentSql = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'sqlite_stat1';";

    public const string ListStatsSql = "SELECT idx FROM sqlite_stat1 WHERE substr(idx, 1, 8) = 'ts_auto.';";

    public const string EnsureStatTableSql = "ANALYZE sqlite_schema;";

    public const string WriteStatSql = "DELETE FROM sqlite_stat1 WHERE idx = @idx; INSERT INTO sqlite_stat1 (tbl, idx, stat) VALUES (@tbl, @idx, @stat);";

    public const string ReloadStatsSql = "ANALYZE sqlite_schema;";

    public const string ListSchemaObjectsSql = "SELECT type, name, tbl_name, sql FROM sqlite_schema WHERE type IN ('table', 'index') AND sql IS NOT NULL;";

    private const string CreatedAtField = "createdAt";

    private const string IfNotExists = "IF NOT EXISTS ";

    private const string AssumedRows = "1048576";

    private const string RowsPerEqualKey = "20";

    private static readonly string[] IndexHeads = ["CREATE INDEX ", "CREATE UNIQUE INDEX "];

    public static DefaultIndex? CreatedAtFor(CollectionDefinition schema)
    {
        if (LeadsDeclaredIndex(schema, CreatedAtField))
        {
            return null;
        }

        var tableName = Identifiers.CollectionTable(schema.Name);
        var table = Identifiers.Quote(tableName);
        return Create($"{NamePrefix}{schema.Name}.created", tableName, table, "_created_at, id", $"{AssumedRows} {RowsPerEqualKey} 1");
    }

    public static bool IsCreatedAtAutoIndex(string indexName, out string collectionName)
    {
        const string suffix = ".created";
        if (indexName.StartsWith(NamePrefix, StringComparison.Ordinal)
            && indexName.EndsWith(suffix, StringComparison.Ordinal)
            && indexName.Length > NamePrefix.Length + suffix.Length)
        {
            collectionName = indexName[NamePrefix.Length..^suffix.Length];
            return true;
        }

        collectionName = string.Empty;
        return false;
    }

    public static List<DefaultIndex> For(CollectionDefinition schema) =>
        For(schema, includeCreatedAt: false);

    public static List<DefaultIndex> For(CollectionDefinition schema, bool includeCreatedAt)
    {
        var tableName = Identifiers.CollectionTable(schema.Name);
        var table = Identifiers.Quote(tableName);
        var indexes = new List<DefaultIndex>(schema.Fields.Count + (includeCreatedAt ? 1 : 0));
        if (includeCreatedAt && CreatedAtFor(schema) is { } createdAt)
        {
            indexes.Add(createdAt);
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

    [GeneratedRegex(@"json_extract\(\s*(?:ts_json\(\s*)?_extra\s*\)?\s*,\s*'\$\.([A-Za-z][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex ExtraPathRegex();

    internal static HashSet<string> ExtraRoots(string sql)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in ExtraPathRegex().Matches(sql))
        {
            roots.Add(match.Groups[1].Value);
        }

        return roots;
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

    public static bool ReadsPromotedFieldFromExtra(CollectionDefinition schema, string stored, string compiled)
    {
        if (schema.Mode != CollectionMode.Hybrid)
        {
            return false;
        }

        var compiledRoots = ExtraRoots(compiled);
        foreach (var root in ExtraRoots(stored))
        {
            if (!compiledRoots.Contains(root) && schema.Fields.Any(field => string.Equals(field.Name, root, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    public static string OrphanWritesSql(CollectionDefinition schema, IReadOnlyList<string> fields)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var notBeaten = OpLogApplier.BuildNotBeatenByLiveSql(schema, table);
        var values = string.Concat(fields.Select(static field => $", json_extract({OpLogPayload.ReadAliased}, '{(field is "createdAt" or "updatedAt" ? "$." : "$.data.")}{field}')"));
        return $"SELECT o.seq, o.op_id, o.origin_node, o.hlc, o.kind, o.collection, o.doc_id, {OpLogPayload.ReadAliased}, o.created_at, o.epoch_hlc, o.epoch_origin{values} FROM _ts_oplog o " +
            "WHERE o.collection = @collection AND o.kind IN (@insert, @update, @upsert) AND o.doc_id IS NOT NULL " +
            $"AND NOT EXISTS (SELECT 1 FROM {table} t WHERE t.id = o.doc_id) " +
            $"AND json_valid({OpLogPayload.ReadAliased}) " +
            $"AND {OpLogApplier.InCurrentIncarnationSql("o")} " +
            $"AND NOT EXISTS (SELECT 1 FROM _ts_oplog n WHERE n.collection = o.collection AND n.doc_id = o.doc_id AND {OpLogApplier.InCurrentIncarnationSql("n")} AND (n.hlc, n.origin_node) > (o.hlc, o.origin_node)) " +
            $"AND NOT EXISTS (SELECT 1 FROM _ts_doc_versions v WHERE v.collection = o.collection AND v.doc_id = o.doc_id AND (v.hlc > o.hlc OR (v.hlc = o.hlc AND v.origin_node > o.origin_node))){notBeaten};";
    }

    public static IReadOnlyList<(string Name, object? Value)> OrphanWritesParameters(string collection, CollectionHistory history) =>
    [
        .. OpLogApplier.IncarnationParameters(history),
        ("@collection", collection),
        ("@insert", OpLogKinds.DocumentInsert),
        ("@update", OpLogKinds.DocumentUpdate),
        ("@upsert", OpLogKinds.DocumentUpsert),
    ];

    public static string RestrictingChildSql(string childCollection, string field) =>
        $"SELECT id FROM {Identifiers.Quote(Identifiers.CollectionTable(childCollection))} WHERE {Identifiers.Quote(Identifiers.FieldColumn(field))} = @id ORDER BY id LIMIT 1;";

    public static string RowPresentSql(string tableName) => $"SELECT EXISTS (SELECT 1 FROM {Identifiers.Quote(tableName)} WHERE id = @id);";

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
