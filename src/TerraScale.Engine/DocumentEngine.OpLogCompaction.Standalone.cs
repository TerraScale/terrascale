using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private async ValueTask VacuumAndRefreshDiskBytesAsync(string databaseKey, int pages, CancellationToken cancellationToken)
    {
        if (_hot.TryEnterReader(databaseKey) is not { } slot)
        {
            return;
        }

        var opened = await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return;
        }

        await using (conn)
        {
            _ = await SqliteAdapter.IncrementalVacuumAsync(conn, null, pages, cancellationToken).ConfigureAwait(false);
        }

        slot.SetDiskBytes(ApproximateDiskBytes(slot.Path));
    }

    private async ValueTask CompactStandaloneInPlaceAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var liveCutoff = now.AddMinutes(1);
        var completed = true;
        OpLogCompactionPlan? plan = null;
        for (var pass = 0; pass < 200; pass++)
        {
            await using var tx = conn.BeginTransaction();
            var stateOutcome = await ReadCompactionStateAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            if (stateOutcome is not CompactionState state || state.LastSeq <= 1)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                break;
            }

            plan ??= new OpLogCompactionPlan(state.RestoreEpoch, [], now, now, 0, 500, 200, TimeSpan.Zero)
            {
                CompactLiveWrites = true,
                Standalone = true,
            };
            if (plan.RestoreEpoch != state.RestoreEpoch)
            {
                plan = plan with { RestoreEpoch = state.RestoreEpoch };
            }

            var window = ResolveWindow(state, plan, null);
            if (window.Horizon <= 0)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                break;
            }

            var found = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                CompactionCandidatesSql,
                CompactionParameters(window.Horizon, plan, liveCutoff, [("@scanned", 0L), ("@limit", 500L)]),
                static reader => reader.GetInt64(0),
                cancellationToken).ConfigureAwait(false);
            if (found is not IReadOnlyList<long> { Count: > 0 } seqs)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                break;
            }

            var seqArray = new long[seqs.Count];
            for (var i = 0; i < seqs.Count; i++)
            {
                seqArray[i] = seqs[i];
            }

            var deleted = await DeleteCandidatesAsync(conn, tx, plan, liveCutoff, window.Horizon, seqArray, cancellationToken).ConfigureAwait(false);
            if (deleted is not CompactionBatch done)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                completed = false;
                break;
            }

            var pruned = await PruneBookmarkBatchAsync(conn, tx, BookmarkFloor(plan, standalone: true), 500, cancellationToken, standalone: true).ConfigureAwait(false);
            if (pruned is not CompactionBatch)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                completed = false;
                break;
            }

            var committed = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            if (committed is not int)
            {
                completed = false;
                break;
            }

            if (done.Removed < 500)
            {
                break;
            }
        }

        if (completed && !cancellationToken.IsCancellationRequested)
        {
            await using var tailTx = conn.BeginTransaction();
            var tailState = await ReadCompactionStateAsync(conn, tailTx, cancellationToken).ConfigureAwait(false);
            if (tailState is CompactionState current && current.LastSeq > 1)
            {
                var tailPlan = plan is not null && plan.RestoreEpoch == current.RestoreEpoch
                    ? plan
                    : new OpLogCompactionPlan(current.RestoreEpoch, [], now, now, 0, 500, 200, TimeSpan.Zero)
                    {
                        CompactLiveWrites = true,
                        Standalone = true,
                    };
                var tail = await HasRemovableTailAsync(conn, tailTx, tailPlan, current, liveCutoff, cancellationToken).ConfigureAwait(false);
                if (tail is true && await ReplaceTailAsync(conn, tailTx, tailPlan, liveCutoff, current.LastSeq, cancellationToken).ConfigureAwait(false) is CompactionBatch { Removed: > 0 })
                {
                    var tailPruned = await PruneBookmarkBatchAsync(conn, tailTx, BookmarkFloor(tailPlan, standalone: true), 500, cancellationToken, standalone: true).ConfigureAwait(false);
                    if (tailPruned is CompactionBatch)
                    {
                        _ = await SqliteAdapter.CommitAsync(tailTx, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tailTx).ConfigureAwait(false);
                    }
                }
                else
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tailTx).ConfigureAwait(false);
                }
            }
            else
            {
                await SqliteAdapter.RollbackQuietlyAsync(tailTx).ConfigureAwait(false);
            }
        }

        _ = await SqliteAdapter.IncrementalVacuumAsync(conn, null, 0, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> CompactAndVacuumStandaloneFileQuietlyAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            var opened = await SqliteAdapter.OpenDirectAsync(path, cancellationToken).ConfigureAwait(false);
            if (opened is not SqliteConnection conn)
            {
                return false;
            }

            await using (conn)
            {
                using var check = conn.CreateCommand();
                check.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '_ts_oplog');";
                var exists = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (exists is not long found || found == 0)
                {
                    return false;
                }

                await CompactStandaloneInPlaceAsync(conn, cancellationToken).ConfigureAwait(false);
                var checkpoint = await SqliteAdapter.CheckpointAsync(conn, truncate: true, cancellationToken).ConfigureAwait(false);
                return checkpoint switch
                {
                    SqliteCheckpointed done => done.Complete,
                    SqliteBusy => false,
                    SqliteStorageFailure => false,
                };
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            return false;
        }
    }
}
