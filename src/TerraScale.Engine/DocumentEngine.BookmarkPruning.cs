using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    internal const string BookmarksPrunedBelowMetaKey = "bookmarks_pruned_below";

    private const string StaleBookmarksSql = """
        SELECT b.origin_node, b.hlc FROM _ts_origin_watermarks w
        CROSS JOIN _ts_superseded_bookmarks b ON b.origin_node = w.origin_node AND b.hlc < MIN(w.max_hlc, @floor)
        """;

    private const string StandaloneStaleBookmarksSql = """
        SELECT b.origin_node, b.hlc FROM _ts_origin_watermarks w
        CROSS JOIN _ts_superseded_bookmarks b ON b.origin_node = w.origin_node AND b.hlc <= w.max_hlc
        """;

    private const string HasStaleBookmarksSql = $"SELECT EXISTS ({StaleBookmarksSql});";

    private const string HasStandaloneStaleBookmarksSql = $"SELECT EXISTS ({StandaloneStaleBookmarksSql});";

    private const string PruneBookmarksSql = $"DELETE FROM _ts_superseded_bookmarks WHERE (origin_node, hlc) IN ({StaleBookmarksSql} LIMIT @limit);";

    private const string PruneStandaloneBookmarksSql = $"DELETE FROM _ts_superseded_bookmarks WHERE (origin_node, hlc) IN ({StandaloneStaleBookmarksSql} LIMIT @limit);";

    private readonly union StaleBookmarksOutcome(bool, StorageFailure);

    private static bool IsStandalonePlan(OpLogCompactionPlan plan) => plan.Standalone && plan.PeerHolds.Count == 0;

    private long BookmarkFloor(OpLogCompactionPlan plan, bool standalone) =>
        Math.Max(0, (standalone ? timeProvider.GetUtcNow() : plan.DeletedCutoff).ToUnixTimeMilliseconds()) << HlcLogicalBits;

    private async ValueTask<StaleBookmarksOutcome> HasStaleBookmarksAsync(SqliteConnection conn, SqliteTransaction tx, OpLogCompactionPlan plan, CancellationToken cancellationToken)
    {
        var standalone = IsStandalonePlan(plan);
        var found = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            standalone ? HasStandaloneStaleBookmarksSql : HasStaleBookmarksSql,
            [("@floor", BookmarkFloor(plan, standalone))],
            static reader => reader.GetBoolean(0),
            cancellationToken).ConfigureAwait(false);
        return found switch
        {
            IReadOnlyList<bool> rows => rows.Count > 0 && rows[0],
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<CompactionBatchOutcome> PruneBookmarksAsync(string databaseKey, OpLogCompactionPlan plan, CancellationToken cancellationToken)
    {
        var standalone = IsStandalonePlan(plan);
        var floor = BookmarkFloor(plan, standalone);
        var removed = 0L;
        var longest = TimeSpan.Zero;
        var batchSize = Math.Max(1, plan.BatchSize);
        for (var i = 0; i < plan.MaxBatches; i++)
        {
            if (plan.BatchPause > TimeSpan.Zero)
            {
                await Task.Delay(plan.BatchPause, timeProvider, cancellationToken).ConfigureAwait(false);
            }

            var batch = await RunCompactionWriteAsync(
                databaseKey,
                plan,
                (conn, tx) => PruneBookmarkBatchAsync(conn, tx, floor, batchSize, cancellationToken, standalone),
                cancellationToken).ConfigureAwait(false);
            if (batch is not CompactionBatch done)
            {
                return batch;
            }

            removed += done.Removed;
            longest = done.GateHold > longest ? done.GateHold : longest;
            if (done.Removed < batchSize)
            {
                break;
            }
        }

        return new CompactionBatch(removed, 0, longest);
    }

    private static async ValueTask<CompactionBatchOutcome> PruneBookmarkBatchAsync(SqliteConnection conn, SqliteTransaction tx, long floor, int limit, CancellationToken cancellationToken, bool standalone = false)
    {
        var raised = await SqliteAdapter.ExecuteAsync(conn, tx, RaiseCompactedThroughSql, [("@key", BookmarksPrunedBelowMetaKey), ("@seq", floor)], cancellationToken).ConfigureAwait(false);
        if (MapReplicationWriteFailure(raised) is { } raiseFailure)
        {
            return raiseFailure;
        }

        var pruned = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            standalone ? PruneStandaloneBookmarksSql : PruneBookmarksSql,
            [("@floor", floor), ("@limit", limit)],
            cancellationToken).ConfigureAwait(false);
        return pruned switch
        {
            int rows => new CompactionBatch(rows, 0, TimeSpan.Zero),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
