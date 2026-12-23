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
        var effects = new DeleteEffects(parentCollection, parentId, deleteHlc, deleteOrigin);
        var header = await SqliteAdapter.ExecuteAsync(
            conn, tx, DeleteEffectSql.Header(Identifiers.Quote(Identifiers.CollectionTable(parentCollection))), effects.Parameters(), cancellationToken).ConfigureAwait(false);
        if (header is not int)
        {
            return header;
        }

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
                        var prior = await SqliteAdapter.ExecuteAsync(conn, tx, edge.CaptureSetNullSql, effects.Parameters(edge, parent.Id, depth + 1), cancellationToken).ConfigureAwait(false);
                        if (prior is not int)
                        {
                            return prior;
                        }

                        if (await refresh.CollectAsync(conn, tx, edge, parent.Id, cancellationToken).ConfigureAwait(false) is { } failure)
                        {
                            return failure;
                        }
                        continue;
                    }

                    var error = edge.CaptureCascadeSql is { } captureSql
                        ? await CaptureCascadeAsync(conn, tx, edge, captureSql, parent.Id, depth + 1, visited, next, effects, cancellationToken).ConfigureAwait(false)
                        : await ReadCascadeChildrenAsync(conn, tx, edge, parent.Id, cancellationToken).ConfigureAwait(false) switch
                        {
                            IReadOnlyList<(string Id, string Snapshot, long Hlc, string Origin)> found => AddUnvisited(edge.Child.Name, found, depth + 1, visited, next, effects),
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

        var saved = await effects.SaveAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return saved is int ? cleaned : saved;
    }

    private static async ValueTask<SqliteWriteOutcome?> CaptureCascadeAsync(
        SqliteConnection conn, SqliteTransaction tx, DeleteChildEdge edge, string captureSql, string parentId, int depth,
        HashSet<CascadeRow> visited, List<CascadeRow> next, DeleteEffects effects, CancellationToken cancellationToken)
    {
        var captured = await SqliteAdapter.ExecuteAsync(conn, tx, captureSql, effects.Parameters(edge, parentId, depth), cancellationToken).ConfigureAwait(false);
        if (captured is not int)
        {
            return captured;
        }

        var rows = await SqliteAdapter.QueryAsync(conn, tx, edge.ChildrenSql, [("@parent", parentId)], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<string> ids => AddUnvisitedIds(edge.Child.Name, ids, visited, next),
            SqliteBusy b => b,
            SqliteStorageFailure s => s,
        };
    }

    private static SqliteWriteOutcome? AddUnvisitedIds(string collection, IReadOnlyList<string> ids, HashSet<CascadeRow> visited, List<CascadeRow> next)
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

    private static SqliteWriteOutcome? AddUnvisited(
        string collection, IReadOnlyList<(string Id, string Snapshot, long Hlc, string Origin)> rows, int depth,
        HashSet<CascadeRow> visited, List<CascadeRow> next, DeleteEffects effects)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = new CascadeRow(collection, rows[i].Id);
            if (visited.Add(row))
            {
                next.Add(row);
                effects.Cascade(collection, rows[i].Id, depth, rows[i].Snapshot, rows[i].Hlc, rows[i].Origin);
            }
        }

        return null;
    }
}
