namespace TerraScale.Engine.Schema;

internal sealed class DeleteChildEdge(CollectionDefinition child, bool cascade, string select)
{
    public CollectionDefinition Child { get; } = child;
    public bool Cascade { get; } = cascade;
    public string SelectChildrenSql { get; } = $"{select} = @parent;";
    public string SelectBulkSql { get; } = $"{select} IN (SELECT value FROM json_each(@parent));";

    internal static bool RefreshesSearch(FieldDefinition field) =>
        field is { Type: FieldType.Ref, OnDelete: OnDeleteAction.SetNull, Searchable: true };

    internal static Dictionary<string, List<DeleteChildEdge>> Build(Dictionary<string, CollectionDefinition> schemas)
    {
        var children = new Dictionary<string, List<DeleteChildEdge>>(StringComparer.Ordinal);
        foreach (var child in schemas.Values)
        {
            for (var i = 0; i < child.Fields.Count; i++)
            {
                var field = child.Fields[i];
                if (field.Type != FieldType.Ref || field.RefCollection is not { } target)
                {
                    continue;
                }

                var cascade = field.OnDelete == OnDeleteAction.Cascade;
                if (!cascade && !RefreshesSearch(field))
                {
                    continue;
                }

                var table = Identifiers.Quote(Identifiers.CollectionTable(child.Name));
                var column = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
                var key = cascade ? "id" : "rowid";
                if (!children.TryGetValue(target, out var list)) { list = []; children[target] = list; }
                list.Add(new DeleteChildEdge(child, cascade, $"SELECT {key} FROM {table} WHERE {column}"));
            }
        }
        return children;
    }
}
