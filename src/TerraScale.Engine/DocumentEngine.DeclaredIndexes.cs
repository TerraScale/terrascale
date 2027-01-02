using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DeclaredIndexKey(string Collection, string IndexName);

public readonly record struct EvictedDocument(string Id, IReadOnlyList<string> CascadedChildren);

public readonly record struct DeclaredIndexRepaired(
    string DatabaseKey,
    string Collection,
    string IndexName,
    long RowsScanned,
    long RowsAfter,
    TimeSpan GateHeld,
    IReadOnlyList<EvictedDocument> Evicted,
    int Reinstated);

public readonly record struct DeclaredIndexBlocked(
    string DatabaseKey,
    string Collection,
    string IndexName,
    string Reason,
    IReadOnlyList<string> RetryOnCollections);

public readonly record struct UnrepairableDeclaredIndex(string Collection, string IndexName, string Reason);

public sealed partial class DocumentEngine
{
    private readonly record struct DeclaredIndexRebuild(
        CollectionDefinition Schema,
        IndexDefinition Index,
        string SqliteName,
        string Sql,
        IReadOnlyList<string> RetryOnCollections);

    private readonly record struct DeclaredIndexesSound(IReadOnlyList<UnrepairableDeclaredIndex> Unrepairable);

    private readonly record struct DeclaredIndexSound;

    private readonly record struct SchemaObject(string Type, string Name, string Table, string Sql);

    private readonly union DeclaredIndexSurveyOutcome(DeclaredIndexRebuild, DeclaredIndexesSound, StorageFailure);

    private readonly union DeclaredIndexVerdict(DeclaredIndexSound, DeclaredIndexRebuild, UnrepairableDeclaredIndex);

    private static async ValueTask<DeclaredIndexSurveyOutcome> SurveyDeclaredIndexesAsync(
        SqliteConnection conn,
        Dictionary<string, CollectionDefinition> schemas,
        IReadOnlySet<DeclaredIndexKey> blocked,
        bool compactStorage,
        CancellationToken cancellationToken)
    {
        var listed = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            DefaultIndexes.ListSchemaObjectsSql,
            [],
            static reader => new SchemaObject(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)),
            cancellationToken).ConfigureAwait(false);
        return listed switch
        {
            IReadOnlyList<SchemaObject> objects => FindDeclaredIndexToRepair(schemas, objects, blocked, compactStorage),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static DeclaredIndexSurveyOutcome FindDeclaredIndexToRepair(
        Dictionary<string, CollectionDefinition> schemas,
        IReadOnlyList<SchemaObject> objects,
        IReadOnlySet<DeclaredIndexKey> blocked,
        bool compactStorage)
    {
        var byName = new Dictionary<string, SchemaObject>(objects.Count, StringComparer.Ordinal);
        foreach (var item in objects)
        {
            byName[item.Name] = item;
        }

        var unrepairable = new List<UnrepairableDeclaredIndex>();
        foreach (var collection in schemas.Keys.Order(StringComparer.Ordinal))
        {
            var schema = schemas[collection];
            foreach (var index in schema.Indexes)
            {
                if (blocked.Contains(new DeclaredIndexKey(collection, index.Name))
                    || SchemaCompiler.IsRedundantDeclaredIndex(schema, index))
                {
                    continue;
                }

                var rebuild = JudgeDeclaredIndex(schemas, schema, index, byName, compactStorage) switch
                {
                    DeclaredIndexSound => (DeclaredIndexRebuild?)null,
                    DeclaredIndexRebuild found => found,
                    UnrepairableDeclaredIndex refused => Note(unrepairable, refused),
                };
                if (rebuild is { } chosen)
                {
                    return chosen;
                }
            }
        }

        return new DeclaredIndexesSound(unrepairable);
    }

    private static DeclaredIndexRebuild? Note(List<UnrepairableDeclaredIndex> unrepairable, UnrepairableDeclaredIndex refused)
    {
        unrepairable.Add(refused);
        return null;
    }

    private static DeclaredIndexVerdict JudgeDeclaredIndex(
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IndexDefinition index,
        Dictionary<string, SchemaObject> byName,
        bool compactStorage)
    {
        var legacy = SchemaCompiler.BuildCreateIndexSql(schema, index, compact: false);
        var compact = SchemaCompiler.BuildCreateIndexSql(schema, index, compact: true);
        return legacy switch
        {
            DdlSql legacyDdl => compact switch
            {
                DdlSql compactDdl => JudgeCompiledIndex(schemas, schema, index, legacyDdl.Sql, compactDdl.Sql, byName, compactStorage),
                SchemaValidationError invalid => new UnrepairableDeclaredIndex(schema.Name, index.Name, invalid.Message),
            },
            SchemaValidationError invalid => new UnrepairableDeclaredIndex(schema.Name, index.Name, invalid.Message),
        };
    }

    private static DeclaredIndexVerdict JudgeCompiledIndex(
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IndexDefinition index,
        string legacySql,
        string compactSql,
        Dictionary<string, SchemaObject> byName,
        bool compactStorage)
    {
        var sqliteName = Identifiers.IndexName(schema.Name, index.Name);
        var tableName = Identifiers.CollectionTable(schema.Name);
        if (!byName.TryGetValue(tableName, out var table) || table.Type != "table")
        {
            return new UnrepairableDeclaredIndex(schema.Name, index.Name, $"table {tableName} is missing");
        }

        if (!byName.TryGetValue(sqliteName, out var present))
        {
            return new UnrepairableDeclaredIndex(schema.Name, index.Name, $"index {sqliteName} is missing; left untouched");
        }

        if (present.Type != "index" || !string.Equals(present.Table, tableName, StringComparison.Ordinal))
        {
            return new UnrepairableDeclaredIndex(schema.Name, index.Name, $"the name {sqliteName} belongs to {present.Type} on {present.Table}");
        }

        if (DefaultIndexes.SameIndexText(present.Sql, legacySql) || DefaultIndexes.SameIndexText(present.Sql, compactSql))
        {
            return new DeclaredIndexSound();
        }

        var rebuildSql = compactStorage || present.Sql.Contains("ts_json(", StringComparison.Ordinal) ? compactSql : legacySql;
        return DefaultIndexes.ReadsPromotedFieldFromExtra(schema, present.Sql, rebuildSql)
            ? new DeclaredIndexRebuild(schema, index, sqliteName, rebuildSql, ReferencingCollections(schemas, schema.Name))
            : new UnrepairableDeclaredIndex(schema.Name, index.Name, $"its stored definition differs from the schema without reading a promoted field from _extra; left untouched: {present.Sql}");
    }

    private static List<string> ReferencingCollections(Dictionary<string, CollectionDefinition> schemas, string collection)
    {
        var found = new List<string> { collection };
        var seen = new HashSet<string>(StringComparer.Ordinal) { collection };
        for (var i = 0; i < found.Count; i++)
        {
            foreach (var candidate in schemas.Values)
            {
                if (!seen.Contains(candidate.Name) && candidate.Fields.Any(field => field.Type == FieldType.Ref && string.Equals(field.RefCollection, found[i], StringComparison.Ordinal)))
                {
                    seen.Add(candidate.Name);
                    found.Add(candidate.Name);
                }
            }
        }

        return found;
    }
}
