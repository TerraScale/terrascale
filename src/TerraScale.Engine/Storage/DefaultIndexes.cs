using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly record struct DefaultIndex(string Name, string Table, string Sql);

internal static class DefaultIndexes
{
    public const string NamePrefix = "ts_auto.";

    public const string ListSql = "SELECT name FROM sqlite_master WHERE type = 'index' AND substr(name, 1, 8) = 'ts_auto.';";

    private const string CreatedAtField = "createdAt";

    public static List<DefaultIndex> For(CollectionDefinition schema)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var indexes = new List<DefaultIndex>(schema.Fields.Count + 1);
        if (!LeadsDeclaredIndex(schema, CreatedAtField))
        {
            indexes.Add(Create($"{NamePrefix}{schema.Name}.created", table, "_created_at, id"));
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field.Type != FieldType.Ref || field.Unique || LeadsDeclaredIndex(schema, field.Name))
            {
                continue;
            }

            indexes.Add(Create($"{NamePrefix}{schema.Name}.ref.{field.Name}", table, Identifiers.Quote(Identifiers.FieldColumn(field.Name))));
        }

        return indexes;
    }

    public static string DropSql(string name) => $"DROP INDEX IF EXISTS {Identifiers.Quote(name)};";

    public static string RowEstimateSql(string table) => $"SELECT COALESCE(MAX(rowid), 0) FROM {table};";

    private static DefaultIndex Create(string name, string table, string columns) =>
        new(name, table, $"CREATE INDEX IF NOT EXISTS {Identifiers.Quote(name)} ON {table} ({columns});");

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
