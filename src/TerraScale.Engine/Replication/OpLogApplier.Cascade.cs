using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    private const int MaxCascadeDepth = 16;

    private const int MaxCascadeRows = 10_000;

    private const string MarkCascadedVersionSql = """
        INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted)
        VALUES (@collection, @docId, @hlc, @origin, 1)
        ON CONFLICT(collection, doc_id) DO UPDATE SET
            deleted = 1,
            origin_node = CASE WHEN (excluded.hlc, excluded.origin_node) > (hlc, origin_node) THEN excluded.origin_node ELSE origin_node END,
            hlc = MAX(hlc, excluded.hlc);
        """;

    private readonly record struct CascadeRow(string Collection, string Id);

    internal static ValueTask<SqliteWriteOutcome> CleanCascadedChildrenAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        CompiledCollection parentCompiled,
        string parentId,
        long deleteHlc,
        string deleteOrigin,
        CancellationToken cancellationToken)
    {
        if (!parentCompiled.HasCascadeChildren)
        {
            return ValueTask.FromResult<SqliteWriteOutcome>(0);
        }

        return CleanCascadedChildrenCompiledAsync(conn, tx, catalog, parentCompiled.Schema.Name, parentId, deleteHlc, deleteOrigin, cancellationToken);
    }

    private static async ValueTask<SqliteWriteOutcome> CleanCascadedChildrenCompiledAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        string parentCollection,
        string parentId,
        long deleteHlc,
        string deleteOrigin,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<CascadeRow> { new(parentCollection, parentId) };
        var frontier = new List<CascadeRow> { new(parentCollection, parentId) };
        var cleaned = 0;
        for (var depth = 0; depth < MaxCascadeDepth && frontier.Count > 0; depth++)
        {
            var next = new List<CascadeRow>();
            for (var i = 0; i < frontier.Count; i++)
            {
                if (!catalog.TryGetCollection(frontier[i].Collection, out var parentCol) || !parentCol.HasCascadeChildren)
                {
                    continue;
                }

                var edges = parentCol.CascadeChildren;
                for (var e = 0; e < edges.Count; e++)
                {
                    var edge = edges[e];
                    var rows = await SqliteAdapter.QueryAsync(
                        conn,
                        tx,
                        edge.SelectChildrenSql,
                        [("@parent", frontier[i].Id)],
                        static reader => reader.GetString(0),
                        cancellationToken).ConfigureAwait(false);
                    var failure = rows switch
                    {
                        IReadOnlyList<string> ids => AddUnvisited(edge.ChildCollection, ids, visited, next),
                        SqliteBusy b => b,
                        SqliteStorageFailure s => (SqliteWriteOutcome?)s,
                    };
                    if (failure is { } failed)
                    {
                        return failed;
                    }
                }
            }

            for (var i = 0; i < next.Count; i++)
            {
                if (++cleaned > MaxCascadeRows)
                {
                    return new SqliteStorageFailure($"Cascade from '{parentCollection}/{parentId}' exceeds {MaxCascadeRows} rows.");
                }

                var child = next[i];
                var removed = await DocumentEngine.RunWriteStepsAsync(
                    [
                        () => FtsIndex.RemoveAsync(conn, tx, child.Collection, child.Id, cancellationToken),
                        () => SqliteAdapter.ExecuteAsync(
                            conn,
                            tx,
                            MarkCascadedVersionSql,
                            [("@collection", child.Collection), ("@docId", child.Id), ("@hlc", deleteHlc), ("@origin", deleteOrigin)],
                            cancellationToken),
                    ],
                    0).ConfigureAwait(false);
                var stepFailure = removed switch
                {
                    int => (SqliteWriteOutcome?)null,
                    SqliteUniqueViolation u => u,
                    SqliteForeignKeyViolation fk => fk,
                    SqliteConstraintViolation c => c,
                    SqliteBusy b => b,
                    SqliteStorageFailure f => f,
                };
                if (stepFailure is { } failed)
                {
                    return failed;
                }
            }

            frontier = next;
        }

        return cleaned;
    }

    internal static async ValueTask<SqliteWriteOutcome> CleanCascadedChildrenAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        string parentCollection,
        string parentId,
        long deleteHlc,
        string deleteOrigin,
        CancellationToken cancellationToken,
        List<string>? removedChildren = null)
    {
        var visited = new HashSet<CascadeRow> { new(parentCollection, parentId) };
        var frontier = new List<CascadeRow> { new(parentCollection, parentId) };
        var cleaned = 0;
        for (var depth = 0; depth < MaxCascadeDepth && frontier.Count > 0; depth++)
        {
            var next = new List<CascadeRow>();
            for (var i = 0; i < frontier.Count; i++)
            {
                var collected = await CollectCascadeChildrenAsync(conn, tx, schemas, frontier[i], visited, next, cancellationToken).ConfigureAwait(false);
                if (collected is { } failure)
                {
                    return failure;
                }
            }

            for (var i = 0; i < next.Count; i++)
            {
                if (++cleaned > MaxCascadeRows)
                {
                    return new SqliteStorageFailure($"Cascade from '{parentCollection}/{parentId}' exceeds {MaxCascadeRows} rows.");
                }

                var child = next[i];
                removedChildren?.Add($"{child.Collection}/{child.Id}");
                var removed = await DocumentEngine.RunWriteStepsAsync(
                    [
                        () => FtsIndex.RemoveAsync(conn, tx, child.Collection, child.Id, cancellationToken),
                        () => SqliteAdapter.ExecuteAsync(
                            conn,
                            tx,
                            MarkCascadedVersionSql,
                            [("@collection", child.Collection), ("@docId", child.Id), ("@hlc", deleteHlc), ("@origin", deleteOrigin)],
                            cancellationToken),
                    ],
                    0).ConfigureAwait(false);
                var stepFailure = removed switch
                {
                    int => (SqliteWriteOutcome?)null,
                    SqliteUniqueViolation u => u,
                    SqliteForeignKeyViolation fk => fk,
                    SqliteConstraintViolation c => c,
                    SqliteBusy b => b,
                    SqliteStorageFailure f => f,
                };
                if (stepFailure is { } failed)
                {
                    return failed;
                }
            }

            frontier = next;
        }

        return cleaned;
    }

    private static async ValueTask<SqliteWriteOutcome?> CollectCascadeChildrenAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CascadeRow parent,
        HashSet<CascadeRow> visited,
        List<CascadeRow> next,
        CancellationToken cancellationToken)
    {
        foreach (var child in schemas.Values)
        {
            for (var f = 0; f < child.Fields.Count; f++)
            {
                var field = child.Fields[f];
                if (field.Type != FieldType.Ref
                    || field.OnDelete != OnDeleteAction.Cascade
                    || !string.Equals(field.RefCollection, parent.Collection, StringComparison.Ordinal))
                {
                    continue;
                }

                var table = Identifiers.Quote(Identifiers.CollectionTable(child.Name));
                var column = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
                var rows = await SqliteAdapter.QueryAsync(
                    conn,
                    tx,
                    $"SELECT id FROM {table} WHERE {column} = @parent;",
                    [("@parent", parent.Id)],
                    static reader => reader.GetString(0),
                    cancellationToken).ConfigureAwait(false);
                var failure = rows switch
                {
                    IReadOnlyList<string> ids => AddUnvisited(child.Name, ids, visited, next),
                    SqliteBusy b => b,
                    SqliteStorageFailure s => (SqliteWriteOutcome?)s,
                };
                if (failure is { } failed)
                {
                    return failed;
                }
            }
        }

        return null;
    }

    private static SqliteWriteOutcome? AddUnvisited(string collection, IReadOnlyList<string> ids, HashSet<CascadeRow> visited, List<CascadeRow> next)
    {
        for (var i = 0; i < ids.Count; i++)
        {
            var row = new CascadeRow(collection, ids[i]);
            if (visited.Add(row))
            {
                next.Add(row);
            }
        }

        return null;
    }
}
