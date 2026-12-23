using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal sealed class DeleteChildEdge(CollectionDefinition child, string field, bool cascade, bool searchable, string statement)
{
    private const string VersionJoin = "LEFT JOIN _ts_doc_versions v ON v.collection = @childCollection AND v.doc_id = t0.id";

    public CollectionDefinition Child { get; } = child;
    public string Field { get; } = field;
    public bool Cascade { get; } = cascade;
    public bool Searchable { get; } = searchable;
    public string Table { get; } = Identifiers.Quote(Identifiers.CollectionTable(child.Name));
    public string Column { get; } = Identifiers.Quote(Identifiers.FieldColumn(field));
    public string SnapshotSql { get; } =
        $"SELECT {DocumentCodec.BuildSelectColumns(child, "t0")}, v.hlc, v.origin_node FROM {Identifiers.Quote(Identifiers.CollectionTable(child.Name))} t0 {VersionJoin} WHERE t0.{Identifiers.Quote(Identifiers.FieldColumn(field))} = @parent;";
    public string ChildrenSql { get; } = $"{statement} = @parent{(!cascade && searchable ? " RETURNING rowid" : "")};";
    public string BulkSql { get; } = $"{statement} IN (SELECT value FROM json_each(@parent)){(!cascade && searchable ? " RETURNING rowid" : "")};";
    public string? CaptureCascadeSql { get; } = cascade
        ? DeleteEffectSql.Cascade(child, Identifiers.Quote(Identifiers.CollectionTable(child.Name)), Identifiers.Quote(Identifiers.FieldColumn(field)))
        : null;
    public string CaptureSetNullSql { get; } = DeleteEffectSql.SetNull(Identifiers.Quote(Identifiers.CollectionTable(child.Name)), Identifiers.Quote(Identifiers.FieldColumn(field)));
    public string CaptureSetNullBulkSql { get; } = DeleteEffectSql.SetNullBulk(Identifiers.Quote(Identifiers.CollectionTable(child.Name)), Identifiers.Quote(Identifiers.FieldColumn(field)));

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
                if (!cascade && field.OnDelete != OnDeleteAction.SetNull)
                {
                    continue;
                }

                var table = Identifiers.Quote(Identifiers.CollectionTable(child.Name));
                var column = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
                var statement = cascade
                    ? $"SELECT id FROM {table} WHERE {column}"
                    : SchemaCompiler.AdvanceSetNullVersionSql(table, column);
                if (!children.TryGetValue(target, out var list)) { list = []; children[target] = list; }
                list.Add(new DeleteChildEdge(child, field.Name, cascade, field.Searchable, statement));
            }
        }
        return children;
    }
}
