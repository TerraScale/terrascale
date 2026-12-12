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

    private static async ValueTask<SqliteWriteOutcome> DeleteReplicatedRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, List<DeleteChildEdge>> children,
        string collection,
        string id,
        long deleteHlc,
        string deleteOrigin,
        CancellationToken cancellationToken,
        List<string>? removedChildren = null)
    {
        var refresh = new FtsIndex.PendingRefresh();
        var table = Identifiers.Quote(Identifiers.CollectionTable(collection));
        return await DocumentEngine.RunWriteStepsAsync(
            [
                () => PrepareDeleteAsync(conn, tx, children, collection, id, deleteHlc, deleteOrigin, refresh, cancellationToken, removedChildren),
                () => FtsIndex.RemoveAsync(conn, tx, collection, id, cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {table} WHERE id = @id;", [("@id", id)], cancellationToken),
                () => refresh.ApplyAsync(conn, tx, cancellationToken),
            ],
            0).ConfigureAwait(false);
    }

    internal static async ValueTask<SqliteWriteOutcome> PrepareDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, List<DeleteChildEdge>> children,
        string parentCollection,
        string parentId,
        long deleteHlc,
        string deleteOrigin,
        FtsIndex.PendingRefresh refresh,
        CancellationToken cancellationToken,
        List<string>? removedChildren = null)
    {
        if (!children.ContainsKey(parentCollection)) { return 0; }
        var visited = new HashSet<CascadeRow> { new(parentCollection, parentId) };
        var frontier = new List<CascadeRow> { new(parentCollection, parentId) };
        var cleaned = 0;
        for (var depth = 0; frontier.Count > 0; depth++)
        {
            var next = new List<CascadeRow>();
            foreach (var parent in frontier)
            {
                if (!children.TryGetValue(parent.Collection, out var edges)) { continue; }
                foreach (var edge in edges)
                {
                    if (!edge.Cascade)
                    {
                        if (await refresh.CollectAsync(conn, tx, edge, parent.Id, cancellationToken).ConfigureAwait(false) is { } failure)
                        {
                            return failure;
                        }
                        continue;
                    }

                    var rows = await SqliteAdapter.QueryAsync(
                        conn,
                        tx,
                        edge.SelectChildrenSql,
                        [("@parent", parent.Id)],
                        static reader => reader.GetString(0),
                        cancellationToken).ConfigureAwait(false);
                    var error = rows switch
                    {
                        IReadOnlyList<string> ids => AddUnvisited(edge.Child.Name, ids, visited, next),
                        SqliteBusy b => b,
                        SqliteStorageFailure s => (SqliteWriteOutcome?)s,
                    };
                    if (error is { } failed)
                    {
                        return failed;
                    }
                }
            }

            if (depth >= MaxCascadeDepth && next.Count > 0)
            {
                return new SqliteStorageFailure($"Cascade from '{parentCollection}/{parentId}' exceeds {MaxCascadeDepth} levels.");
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
