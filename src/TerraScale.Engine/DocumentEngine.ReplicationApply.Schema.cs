using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static bool BuildsSchema(OpLogEntry entry) =>
        entry.Kind is OpLogKinds.CollectionCreate or OpLogKinds.CollectionAddRelation;

    private static int FindCleanRun(IReadOnlyList<OpLogEntry> entries, int start)
    {
        if (entries[start] is not { } first || !BuildsSchema(first))
        {
            return FindCleanDocumentRun(entries, start);
        }

        var limit = Math.Min(entries.Count, start + MaxCleanBatchOps);
        var i = start;
        while (i < limit && entries[i] is { } received && BuildsSchema(received) && OpLogApplier.Validate(OpLogApplier.WithPayloadEpoch(received)) is null)
        {
            i++;
        }

        return i;
    }

    private static CompiledSchemaCatalog GrowingCatalog(CompiledSchemaCatalog catalog) =>
        new(new Dictionary<string, CollectionDefinition>(catalog.Schemas, StringComparer.Ordinal), catalog.Collections, catalog.DeleteChildren);

    private static async ValueTask<bool> GrowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        string collection,
        CancellationToken cancellationToken)
    {
        var stored = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT definition FROM _ts_collections WHERE name = @name;",
            [("@name", collection)],
            static reader => reader.GetString(0),
            cancellationToken).ConfigureAwait(false);
        if (stored is not IReadOnlyList<string> { Count: 1 } found || SharedDefinitions.Parse(found[0]) is not CollectionDefinition definition)
        {
            return false;
        }

        catalog.Schemas[collection] = definition;
        await Task.Yield();
        return true;
    }

    private void ForgetSchemaRun(string databaseKey, IReadOnlyList<OpLogEntry> entries, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (entries[i] is { } entry && BuildsSchema(entry))
            {
                ForgetCollectionEpoch(databaseKey, entry.Collection);
            }
        }
    }
}
