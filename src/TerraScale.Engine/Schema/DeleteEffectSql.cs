using System.Text;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal static class DeleteEffectSql
{
    private const string Columns =
        "parent_collection, parent_id, delete_hlc, delete_origin, child_collection, child_id, field, depth, ref_id, snapshot, child_hlc, child_origin, mark_hlc, mark_origin, stamp";

    private const string VersionJoin = "LEFT JOIN _ts_doc_versions v ON v.collection = @childCollection AND v.doc_id = t0.id";

    private const string ChildVersion = "COALESCE(v.hlc, 0), COALESCE(v.origin_node, '')";

    public static string Header(string quotedParentTable) =>
        $"INSERT INTO _ts_delete_effects ({Columns}) SELECT @parentCollection, t0.id, @deleteHlc, @deleteOrigin, '', '', '', 0, NULL, NULL, 0, '', 0, '', t0._created_at FROM {quotedParentTable} t0 WHERE t0.id = @parentId ON CONFLICT DO NOTHING;";

    public static string HeaderBulk(string quotedParentTable) =>
        $"WITH p(id, hlc) AS MATERIALIZED (SELECT value ->> 'i', value ->> 'h' FROM json_each(@parents)) INSERT INTO _ts_delete_effects ({Columns}) SELECT @parentCollection, t0.id, p.hlc, @deleteOrigin, '', '', '', 0, NULL, NULL, 0, '', 0, '', t0._created_at FROM p JOIN {quotedParentTable} t0 ON t0.id = p.id WHERE true ON CONFLICT DO NOTHING;";

    public static string SetNull(string quotedTable, string quotedColumn) =>
        $"INSERT INTO _ts_delete_effects ({Columns}) SELECT @parentCollection, @parentId, @deleteHlc, @deleteOrigin, @childCollection, t0.id, @field, @depth, @parent, NULL, {ChildVersion}, {ChildVersion}, t0._updated_at FROM {quotedTable} t0 {VersionJoin} WHERE t0.{quotedColumn} = @parent ON CONFLICT DO NOTHING;";

    public static string SetNullBulk(string quotedTable, string quotedColumn) =>
        $"WITH p(id, hlc) AS MATERIALIZED (SELECT value ->> 'i', value ->> 'h' FROM json_each(@parents)) INSERT INTO _ts_delete_effects ({Columns}) SELECT @parentCollection, p.id, p.hlc, @deleteOrigin, @childCollection, t0.id, @field, 1, p.id, NULL, {ChildVersion}, {ChildVersion}, t0._updated_at FROM p JOIN {quotedTable} t0 ON t0.{quotedColumn} = p.id {VersionJoin} WHERE true ON CONFLICT DO NOTHING;";

    public static string? Cascade(CollectionDefinition child, string quotedTable, string quotedColumn)
    {
        if (Snapshot(child) is not { } snapshot) { return null; }
        const string later = "(COALESCE(v.hlc, 0), COALESCE(v.origin_node, '')) > (@deleteHlc, @deleteOrigin)";
        return $"INSERT INTO _ts_delete_effects ({Columns}) SELECT @parentCollection, @parentId, @deleteHlc, @deleteOrigin, @childCollection, t0.id, '', @depth, NULL, {snapshot}, {ChildVersion}, "
            + $"CASE WHEN {later} THEN v.hlc ELSE @deleteHlc END, CASE WHEN {later} THEN v.origin_node ELSE @deleteOrigin END, NULL "
            + $"FROM {quotedTable} t0 {VersionJoin} WHERE t0.{quotedColumn} = @parent ON CONFLICT DO NOTHING;";
    }

    private static string? Snapshot(CollectionDefinition child)
    {
        if (child.Mode != CollectionMode.Schemaless
            && (child.Fields.Count > CompiledCollection.MaxSqlJsonObjectFields || CompiledCollection.ContainsRealField(child.Fields)))
        {
            return null;
        }

        var sb = new StringBuilder(256);
        CompiledCollection.AppendExportRowHeader(sb);
        switch (child.Mode)
        {
            case CollectionMode.Schemaless:
                sb.Append("CASE WHEN json_valid(t0._data) AND json_type(t0._data) = 'object' THEN json(t0._data) ELSE json('{}') END");
                break;
            case CollectionMode.Hybrid:
                sb.Append("json_patch(");
                CompiledCollection.AppendJsonObjectFieldsSql(sb, child.Fields, null);
                sb.Append(", CASE WHEN json_valid(t0._extra) AND json_type(t0._extra) = 'object' THEN t0._extra ELSE '{}' END)");
                break;
            case CollectionMode.Schema:
                CompiledCollection.AppendJsonObjectFieldsSql(sb, child.Fields, null);
                break;
        }

        sb.Append(')');
        return sb.ToString();
    }
}
