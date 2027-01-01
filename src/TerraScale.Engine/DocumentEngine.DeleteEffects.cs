using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct SplitCascadeCount(string DatabaseKey, long Children, long Parents);

public readonly union SplitCascadeOutcome(SplitCascadeCount, DatabaseNotLocal, StorageFailure);

public sealed partial class DocumentEngine
{
    private const string CountSplitCascadeSql = """
        SELECT COUNT(*), COUNT(DISTINCT d.collection || '/' || d.doc_id)
        FROM _ts_doc_versions c
        JOIN _ts_oplog d ON d.origin_node = c.origin_node AND d.hlc = c.hlc AND d.kind = 'doc_delete'
        JOIN _ts_doc_versions p ON p.collection = d.collection AND p.doc_id = d.doc_id
        WHERE c.deleted = 1
          AND p.deleted = 0
          AND (p.hlc > d.hlc OR (p.hlc = d.hlc AND p.origin_node > d.origin_node))
          AND NOT (c.collection = d.collection AND c.doc_id = d.doc_id)
          AND NOT EXISTS (
              SELECT 1 FROM _ts_oplog o
              WHERE o.collection = c.collection AND o.doc_id = c.doc_id AND o.hlc = c.hlc AND o.origin_node = c.origin_node);
        """;

    public static readonly TimeSpan DeleteEffectsRetention = TimeSpan.FromDays(7);

    private static readonly TimeSpan DeleteEffectsPruneEvery = TimeSpan.FromHours(1);

    private const string PruneDeleteEffectsSql = """
        DELETE FROM _ts_delete_effects WHERE (parent_collection, parent_id, delete_hlc, delete_origin) IN (
            SELECT DISTINCT parent_collection, parent_id, delete_hlc, delete_origin FROM _ts_delete_effects WHERE delete_hlc < @floor LIMIT @limit);
        """;

    private const string OldestDeleteEffectSql = "SELECT COALESCE(MIN(delete_hlc), 0) FROM _ts_delete_effects;";

    private readonly ConcurrentDictionary<string, DateTimeOffset> _deleteEffectsPrunedAt = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _deleteEffectsExpireAt = new(StringComparer.Ordinal);

    private DateTimeOffset? DeleteEffectsExpireAt(string databaseKey) =>
        _deleteEffectsExpireAt.TryGetValue(databaseKey, out var at) ? at : null;

    private async ValueTask<CompactionBatchOutcome> PruneDeleteEffectsDueAsync(string databaseKey, OpLogCompactionPlan plan, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (_deleteEffectsPrunedAt.TryGetValue(databaseKey, out var last) && now - last < DeleteEffectsPruneEvery)
        {
            return new CompactionBatch(0, 0, TimeSpan.Zero);
        }

        var cutoff = now - DeleteEffectsRetention < plan.DeletedCutoff ? now - DeleteEffectsRetention : plan.DeletedCutoff;
        var floor = Math.Max(0, cutoff.ToUnixTimeMilliseconds()) << HlcLogicalBits;
        var removed = 0L;
        var longest = TimeSpan.Zero;
        var batchSize = Math.Max(1, plan.BatchSize);
        for (var i = 0; i < plan.MaxBatches; i++)
        {
            var batch = await RunCompactionWriteAsync(
                databaseKey,
                plan,
                (conn, tx) => PruneDeleteEffectsBatchAsync(conn, tx, floor, batchSize, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (batch is not CompactionBatch done)
            {
                return batch;
            }

            removed += done.Removed;
            longest = done.GateHold > longest ? done.GateHold : longest;
            if (done.Removed < batchSize)
            {
                _deleteEffectsPrunedAt[databaseKey] = now;
                var oldestHlc = done.MaxRemovedSeq;
                if (oldestHlc > 0)
                {
                    _deleteEffectsExpireAt[databaseKey] = DateTimeOffset.FromUnixTimeMilliseconds(oldestHlc >> HlcLogicalBits) + DeleteEffectsRetention;
                }
                else
                {
                    _deleteEffectsExpireAt.TryRemove(databaseKey, out _);
                }

                break;
            }
        }

        return new CompactionBatch(removed, 0, longest);
    }

    private static async ValueTask<CompactionBatchOutcome> PruneDeleteEffectsBatchAsync(SqliteConnection conn, SqliteTransaction tx, long floor, int limit, CancellationToken cancellationToken)
    {
        var pruned = await SqliteAdapter.ExecuteAsync(conn, tx, PruneDeleteEffectsSql, [("@floor", floor), ("@limit", limit)], cancellationToken).ConfigureAwait(false);
        if (pruned is int count && count < limit)
        {
            var oldest = await SqliteAdapter.QueryAsync(conn, tx, OldestDeleteEffectSql, [], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
            return oldest switch
            {
                IReadOnlyList<long> rows => new CompactionBatch(count, rows.Count > 0 ? rows[0] : 0, TimeSpan.Zero),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }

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

    public ValueTask<ExportSnapshotOutcome> ExportCustomerBackupAsync(
        string databaseKey,
        string destinationFilePath,
        Func<SafeFileHandle, long, CancellationToken, ValueTask>? paced,
        CancellationToken cancellationToken = default) =>
        ExportSnapshotAsync(databaseKey, destinationFilePath, durable: false, OpLogApplier.ForgetAllDeleteEffectsSql, paced, cancellationToken);

    public static async ValueTask<StorageFailure?> ForgetDeleteEffectsInCopyAsync(string path, CancellationToken cancellationToken) =>
        await SqliteAdapter.ScrubCopyAsync(path, "_ts_delete_effects", OpLogApplier.ForgetAllDeleteEffectsSql, cancellationToken).ConfigureAwait(false) is { } failure
            ? new StorageFailure(failure.Detail)
            : null;

    public async ValueTask<SplitCascadeOutcome> CountSplitCascadeChildrenAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await CountSplitCascadeAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<SplitCascadeOutcome> CountSplitCascadeAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                CountSplitCascadeSql,
                [],
                static reader => (Children: reader.GetInt64(0), Parents: reader.GetInt64(1)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<(long Children, long Parents)> found when found.Count > 0 => new SplitCascadeCount(databaseKey, found[0].Children, found[0].Parents),
                IReadOnlyList<(long Children, long Parents)> => new SplitCascadeCount(databaseKey, 0, 0),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }
}
