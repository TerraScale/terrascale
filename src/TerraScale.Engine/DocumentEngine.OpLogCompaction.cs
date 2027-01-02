using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    internal const string CompactedThroughMetaKey = "oplog_compacted_through";

    internal const string QueueCompactedThroughMetaKey = "queue_oplog_compacted_through";

    public static readonly TimeSpan SettledOpRetention = TimeSpan.FromHours(6);

    private const long SettledMinLastSeq = 500;

    public Func<bool>? StandaloneCheck { get; set; }

    private const string CompactionTotalsSql = """
        SELECT COALESCE((SELECT MAX(seq) FROM _ts_oplog), 0),
               (SELECT COUNT(*) FROM _ts_oplog),
               COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @epochKey), 0),
               COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @floorKey), 0),
               (SELECT created_at FROM _ts_oplog ORDER BY seq DESC LIMIT 1);
        """;

    private const string CompactionConsumerSql =
        "SELECT consumer, seq, updated_at FROM _ts_local_consumers WHERE node_id = @node ORDER BY seq ASC LIMIT 1;";

    private const string OldestRetainedSql =
        "SELECT seq, created_at FROM _ts_oplog WHERE seq > @scanned AND created_at >= @cutoff ORDER BY seq ASC LIMIT 1;";

    private const string RaiseCompactedThroughSql = """
        INSERT INTO _ts_meta (key, value) VALUES (@key, CAST(@seq AS TEXT))
        ON CONFLICT(key) DO UPDATE SET value = excluded.value WHERE CAST(value AS INTEGER) < CAST(excluded.value AS INTEGER);
        """;

    private const string FlushOriginWatermarksSql = """
        INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at)
        SELECT origin_node, MAX(seq), MAX(hlc), @now FROM _ts_oplog
        WHERE seq IN (SELECT value FROM json_each(@seqs))
        GROUP BY origin_node
        ON CONFLICT(origin_node) DO UPDATE SET
            max_seq = MAX(max_seq, excluded.max_seq),
            max_hlc = MAX(max_hlc, excluded.max_hlc),
            updated_at = excluded.updated_at;
        """;

    private static readonly string CompactionCandidatesSql = $"""
        SELECT o.seq FROM _ts_oplog o
        WHERE o.seq IN (
                SELECT w.seq FROM _ts_oplog w WHERE w.seq > @scanned AND w.seq <= @horizon
                UNION
                SELECT p.seq FROM (SELECT DISTINCT r.collection, r.doc_id FROM _ts_oplog r WHERE r.seq > @scanned AND r.doc_id IS NOT NULL) t
                JOIN _ts_oplog p ON p.collection = t.collection AND p.doc_id = t.doc_id
                WHERE p.seq <= @scanned)
          AND o.seq <= @horizon
          AND o.created_at < @cutoff
          AND ((o.doc_id IS NOT NULL AND {ReplicationSchema.CompactionRemovableWithLiveSql})
               OR o.kind = '{OpLogKinds.Queue}')
        ORDER BY o.seq ASC
        LIMIT @limit;
        """;

    private static readonly string CompactionDeleteSql = $"""
        DELETE FROM _ts_oplog WHERE seq IN (
            SELECT o.seq FROM _ts_oplog o
            WHERE o.seq IN (SELECT value FROM json_each(@seqs))
              AND o.seq <= @horizon
              AND o.seq < (SELECT MAX(m.seq) FROM _ts_oplog m)
              AND o.seq <= COALESCE((SELECT MIN(c.seq) FROM _ts_local_consumers c WHERE c.node_id = @node), o.seq)
              AND o.created_at < @cutoff
              AND ((o.doc_id IS NOT NULL AND {ReplicationSchema.CompactionRemovableWithLiveSql})
                   OR o.kind = '{OpLogKinds.Queue}'))
        RETURNING seq, kind;
        """;

    private readonly record struct CompactionState(long LastSeq, long Rows, long RestoreEpoch, long CompactedThrough, DateTimeOffset? LastWriteAt, OpLogConsumerHold? Consumer);

    private readonly union CompactionStateOutcome(CompactionState, StorageFailure);

    private readonly record struct RetainedRow(long Seq, DateTimeOffset CreatedAt);

    private readonly record struct NothingRetained;

    private readonly union RetainedRowOutcome(RetainedRow, NothingRetained, StorageFailure);

    private readonly record struct CompactionSurvey(CompactionState State, CompactionWindow Window, IReadOnlyList<long> Candidates, RetainedRow? OldestRetained, bool StaleBookmarks)
    {
        public bool RemovableTail { get; init; }
    }

    private readonly union CompactionSurveyOutcome(CompactionSurvey, StorageFailure);

    private readonly record struct CompactionBatch(long Removed, long MaxRemovedSeq, TimeSpan GateHold);

    private readonly union CompactionBatchOutcome(CompactionBatch, OpLogCompactionCold, OpLogEpochMoved, StorageFailure);

    private readonly record struct CompactionWindow(long Horizon, long SettledHorizon, OpLogHolder HeldBy);

    public async ValueTask<OpLogCompactionOutcome> CompactOpLogAsync(string databaseKey, OpLogCompactionPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!Identifiers.IsValidDatabaseKey(databaseKey) || _hot.TryEnterReader(databaseKey) is not { } slot)
        {
            return new OpLogCompactionCold(databaseKey);
        }

        var opened = await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        var surveyed = opened switch
        {
            SqliteConnection conn => await SurveyCompactionAsync(conn, plan, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        return surveyed switch
        {
            CompactionSurvey survey when survey.State.RestoreEpoch != plan.RestoreEpoch => new OpLogEpochMoved(databaseKey, survey.State.RestoreEpoch),
            CompactionSurvey survey => await RemoveCandidatesAsync(databaseKey, plan, survey, cancellationToken).ConfigureAwait(false),
            StorageFailure failure => failure,
        };
    }

    private async ValueTask<CompactionSurveyOutcome> SurveyCompactionAsync(SqliteConnection conn, OpLogCompactionPlan plan, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var db = SqliteRaw.GetHandle(conn);
            await using var stop = cancellationToken.Register(static state => raw.sqlite3_interrupt((sqlite3)state!), db);
            await using var tx = conn.BeginTransaction(deferred: true);
            var state = await ReadCompactionStateAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var settledCutoff = ResolveSettledCutoff(plan);
            var survey = state switch
            {
                CompactionState current => await SurveyStateAsync(conn, tx, plan, current, settledCutoff, cancellationToken).ConfigureAwait(false),
                StorageFailure failure => failure,
            };
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return survey;
        }
    }

    private async ValueTask<CompactionSurveyOutcome> SurveyStateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogCompactionPlan plan,
        CompactionState state,
        DateTimeOffset settledCutoff,
        CancellationToken cancellationToken)
    {
        var liveCutoff = ResolveLiveCutoff(plan);
        var limitless = ResolveWindow(state, plan, null);
        var scanned = Math.Min(plan.ScannedThrough, limitless.Horizon);
        var oldestCutoff = !plan.CompactLiveWrites && limitless.SettledHorizon > 0 && state.LastSeq > SettledMinLastSeq && settledCutoff < liveCutoff
            ? settledCutoff
            : liveCutoff;
        var cutoff = QueryCompiler.FormatTimestamp(oldestCutoff);
        var retained = await QueryOldestRetainedAsync(conn, tx, scanned, cutoff, cancellationToken).ConfigureAwait(false);
        var oldest = retained switch
        {
            RetainedRow row => row,
            NothingRetained => (RetainedRow?)null,
            StorageFailure => null,
        };
        if (retained is StorageFailure retainedFailure)
        {
            return retainedFailure;
        }

        var window = ResolveWindow(state, plan, oldest);
        if (window.Horizon <= 0 || state.RestoreEpoch != plan.RestoreEpoch)
        {
            return new CompactionSurvey(state, window, [], oldest, StaleBookmarks: false);
        }

        var stale = await HasStaleBookmarksAsync(conn, tx, plan, cancellationToken).ConfigureAwait(false);
        if (stale is StorageFailure staleFailure)
        {
            return staleFailure;
        }

        var found = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            CompactionCandidatesSql,
            CompactionParameters(window.Horizon, window.SettledHorizon, plan, liveCutoff, settledCutoff, [("@scanned", scanned), ("@limit", (long)plan.BatchSize * plan.MaxBatches)]),
            static reader => reader.GetInt64(0),
            cancellationToken).ConfigureAwait(false);
        var tail = await HasRemovableTailAsync(conn, tx, plan, state, liveCutoff, cancellationToken).ConfigureAwait(false);
        if (tail is StorageFailure tailFailure)
        {
            return tailFailure;
        }

        return found switch
        {
            IReadOnlyList<long> rows => new CompactionSurvey(state, window, rows, oldest, stale is true) { RemovableTail = tail is true },
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private DateTimeOffset ResolveLiveCutoff(OpLogCompactionPlan plan) =>
        plan.CompactLiveWrites && plan.Standalone && plan.PeerHolds.Count == 0
            ? timeProvider.GetUtcNow().AddMinutes(1)
            : plan.RetentionCutoff;

    private static CompactionWindow ResolveWindow(CompactionState state, OpLogCompactionPlan plan, RetainedRow? oldest)
    {
        var horizon = state.LastSeq - 1;
        OpLogHolder holder = new OpLogNotHeld();
        for (var i = 0; i < plan.PeerHolds.Count; i++)
        {
            var hold = plan.PeerHolds[i];
            var held = hold.Seq <= state.LastSeq ? Math.Max(0, hold.Seq) : 0;
            if (held < horizon)
            {
                horizon = held;
                holder = new OpLogHeldByPeer(hold.PeerNode, held);
            }
        }

        if (state.Consumer is { } consumer && consumer.Seq < horizon)
        {
            horizon = Math.Max(0, consumer.Seq);
            holder = new OpLogHeldByConsumer(consumer);
        }

        var settledHorizon = plan.SettledHorizon > 0 && horizon > 0
            ? Math.Min(horizon, plan.SettledHorizon)
            : 0;

        if (holder is OpLogHeldByPeer or OpLogHeldByConsumer)
        {
            return new CompactionWindow(horizon, settledHorizon, holder);
        }

        return oldest is { } row && row.Seq <= horizon
            ? new CompactionWindow(horizon, settledHorizon, new OpLogHeldByRetention(plan.RetentionCutoff))
            : new CompactionWindow(horizon, settledHorizon, holder);
    }

    private DateTimeOffset ResolveSettledCutoff(OpLogCompactionPlan plan)
    {
        var floor = timeProvider.GetUtcNow() - SettledOpRetention;
        return floor < plan.RetentionCutoff ? floor : plan.RetentionCutoff;
    }

    private static List<(string Name, object? Value)> CompactionParameters(
        long horizon,
        OpLogCompactionPlan plan,
        DateTimeOffset liveCutoff,
        IEnumerable<(string Name, object? Value)> extra) =>
        CompactionParameters(horizon, 0, plan, liveCutoff, DateTimeOffset.MinValue, extra);

    private static List<(string Name, object? Value)> CompactionParameters(
        long horizon,
        long settledHorizon,
        OpLogCompactionPlan plan,
        DateTimeOffset liveCutoff,
        DateTimeOffset settledCutoff,
        IEnumerable<(string Name, object? Value)> extra)
    {
        var formattedLiveCutoff = QueryCompiler.FormatTimestamp(liveCutoff);
        List<(string Name, object? Value)> parameters =
        [
            ("@horizon", horizon),
            ("@settledHorizon", settledHorizon),
            ("@cutoff", formattedLiveCutoff),
            ("@liveCutoff", formattedLiveCutoff),
            ("@deletedCutoff", QueryCompiler.FormatTimestamp(plan.DeletedCutoff)),
            ("@settledCutoff", QueryCompiler.FormatTimestamp(settledCutoff)),
            ("@settledMinLastSeq", SettledMinLastSeq),
            ("@compactLive", plan.CompactLiveWrites ? 1L : 0L),
            ("@standalone", plan.Standalone && plan.PeerHolds.Count == 0 ? 1L : 0L),
            ("@insert", OpLogKinds.DocumentInsert),
            ("@update", OpLogKinds.DocumentUpdate),
            ("@upsert", OpLogKinds.DocumentUpsert),
        ];
        parameters.AddRange(extra);
        return parameters;
    }

    private async ValueTask<CompactionStateOutcome> ReadCompactionStateAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken cancellationToken)
    {
        var totals = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            CompactionTotalsSql,
            [("@epochKey", RestoreEpochMetaKey), ("@floorKey", CompactedThroughMetaKey)],
            static reader => new CompactionState(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.IsDBNull(4) ? null : QueryCompiler.ParseTimestamp(reader.GetString(4)), null),
            cancellationToken).ConfigureAwait(false);
        if (totals is not IReadOnlyList<CompactionState> { Count: > 0 } found)
        {
            return totals switch
            {
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<CompactionState> => new StorageFailure("Op-log totals returned no row."),
            };
        }

        var consumers = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            CompactionConsumerSql,
            [("@node", nodeId)],
            static reader => new OpLogConsumerHold(reader.GetString(0), reader.GetInt64(1), QueryCompiler.ParseTimestamp(reader.GetString(2))),
            cancellationToken).ConfigureAwait(false);
        return consumers switch
        {
            IReadOnlyList<OpLogConsumerHold> rows => found[0] with { Consumer = rows.Count > 0 ? rows[0] : null },
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<RetainedRowOutcome> QueryOldestRetainedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long scanned,
        string cutoff,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            OldestRetainedSql,
            [("@scanned", scanned), ("@cutoff", cutoff)],
            static reader => new RetainedRow(reader.GetInt64(0), QueryCompiler.ParseTimestamp(reader.GetString(1))),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<RetainedRow> found when found.Count > 0 => found[0],
            IReadOnlyList<RetainedRow> => new NothingRetained(),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<OpLogCompactionOutcome> RemoveCandidatesAsync(
        string databaseKey,
        OpLogCompactionPlan plan,
        CompactionSurvey survey,
        CancellationToken cancellationToken)
    {
        var liveCutoff = ResolveLiveCutoff(plan);
        var removed = 0L;
        var floor = survey.State.CompactedThrough;
        var longest = TimeSpan.Zero;
        var batches = 0;
        var batchSize = Math.Max(1, plan.BatchSize);
        for (var start = 0; start < survey.Candidates.Count; start += batchSize)
        {
            if (batches > 0 && plan.BatchPause > TimeSpan.Zero)
            {
                await Task.Delay(plan.BatchPause, timeProvider, cancellationToken).ConfigureAwait(false);
            }

            var count = Math.Min(batchSize, survey.Candidates.Count - start);
            var seqs = new long[count];
            for (var i = 0; i < count; i++)
            {
                seqs[i] = survey.Candidates[start + i];
            }

            var batch = await RunCompactionWriteAsync(
                databaseKey,
                plan,
                (conn, tx) => DeleteCandidatesAsync(conn, tx, plan, liveCutoff, survey.Window.Horizon, survey.Window.SettledHorizon, seqs, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (batch is not CompactionBatch done)
            {
                return MapBatchStop(batch);
            }

            batches++;
            removed += done.Removed;
            floor = Math.Max(floor, done.MaxRemovedSeq);
            longest = done.GateHold > longest ? done.GateHold : longest;
        }

        var more = survey.Candidates.Count >= (long)batchSize * plan.MaxBatches;
        var tailWaits = survey.RemovableTail && !more && !TailIsPassed(survey.State, plan);
        if (survey.RemovableTail && !more && !tailWaits)
        {
            var tail = await RunCompactionWriteAsync(
                databaseKey,
                plan,
                (conn, tx) => ReplaceTailAsync(conn, tx, plan, liveCutoff, survey.State.LastSeq, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (tail is not CompactionBatch replaced)
            {
                return MapBatchStop(tail);
            }

            removed += replaced.Removed;
            floor = Math.Max(floor, replaced.MaxRemovedSeq);
            longest = replaced.GateHold > longest ? replaced.GateHold : longest;
        }

        var bookmarks = survey.StaleBookmarks || removed > 0
            ? await PruneBookmarksAsync(databaseKey, plan, cancellationToken).ConfigureAwait(false)
            : new CompactionBatch(0, 0, TimeSpan.Zero);
        if (bookmarks is not CompactionBatch pruned)
        {
            return MapBatchStop(bookmarks);
        }

        longest = pruned.GateHold > longest ? pruned.GateHold : longest;
        var effects = await PruneDeleteEffectsDueAsync(databaseKey, plan, cancellationToken).ConfigureAwait(false);
        if (effects is not CompactionBatch expired)
        {
            return MapBatchStop(effects);
        }

        longest = expired.GateHold > longest ? expired.GateHold : longest;
        if (removed > 0 || pruned.Removed > 0 || expired.Removed > 0)
        {
            await VacuumAndRefreshDiskBytesAsync(databaseKey, plan.Standalone ? 0 : 4096, cancellationToken).ConfigureAwait(false);
        }
        var frontier = survey.OldestRetained is { } retained && retained.Seq <= survey.Window.Horizon ? retained.Seq - 1 : survey.Window.Horizon;
        return new OpLogCompactionPass(
            databaseKey,
            survey.State.RestoreEpoch,
            survey.State.LastSeq,
            survey.State.Rows - removed,
            survey.Window.Horizon,
            survey.Window.HeldBy,
            removed,
            floor,
            more ? Math.Min(plan.ScannedThrough, survey.Window.Horizon) : Math.Max(0, frontier),
            survey.OldestRetained?.CreatedAt,
            survey.State.LastWriteAt,
            more || pruned.Removed >= (long)batchSize * plan.MaxBatches,
            batches,
            longest)
        {
            DeleteEffectsExpireAt = DeleteEffectsExpireAt(databaseKey),
            TailWaits = tailWaits,
        };
    }

    private async ValueTask<CompactionBatchOutcome> RunCompactionWriteAsync(
        string databaseKey,
        OpLogCompactionPlan plan,
        Func<SqliteConnection, SqliteTransaction, ValueTask<CompactionBatchOutcome>> write,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var started = timeProvider.GetTimestamp();
        if (!_hot.IsHot(databaseKey))
        {
            return new OpLogCompactionCold(databaseKey);
        }

        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var outcome = opened switch
        {
            SqliteConnection conn => await CommitCompactionWriteAsync(conn, databaseKey, plan.RestoreEpoch, write, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        return outcome switch
        {
            CompactionBatch done => done with { GateHold = timeProvider.GetElapsedTime(started) },
            OpLogCompactionCold cold => cold,
            OpLogEpochMoved moved => moved,
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<CompactionBatchOutcome> CommitCompactionWriteAsync(
        SqliteConnection conn,
        string databaseKey,
        long restoreEpoch,
        Func<SqliteConnection, SqliteTransaction, ValueTask<CompactionBatchOutcome>> write,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction();
            var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            var outcome = epoch switch
            {
                long current when current == restoreEpoch => await write(conn, tx).ConfigureAwait(false),
                long current => new OpLogEpochMoved(databaseKey, current),
                StorageFailure failure => failure,
            };
            if (outcome is not CompactionBatch done)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return outcome;
            }

            var committed = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            return MapReplicationWriteFailure(committed) is { } commitFailure ? commitFailure : done;
        }
    }

    private ValueTask<CompactionBatchOutcome> DeleteCandidatesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogCompactionPlan plan,
        DateTimeOffset liveCutoff,
        long horizon,
        long[] seqs,
        CancellationToken cancellationToken) =>
        DeleteCandidatesAsync(conn, tx, plan, liveCutoff, horizon, 0, seqs, cancellationToken);

    private async ValueTask<CompactionBatchOutcome> DeleteCandidatesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogCompactionPlan plan,
        DateTimeOffset liveCutoff,
        long horizon,
        long settledHorizon,
        long[] seqs,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var list = string.Join(',', Array.ConvertAll(seqs, static seq => seq.ToString(CultureInfo.InvariantCulture)));
        var sequenceJson = $"[{list}]";
        var flushed = await SqliteAdapter.ExecuteAsync(conn, tx, FlushOriginWatermarksSql, [("@seqs", sequenceJson), ("@now", now)], cancellationToken).ConfigureAwait(false);
        if (flushed is not int)
        {
            return flushed switch
            {
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                int => new StorageFailure("Unexpected watermark flush outcome."),
            };
        }

        var settledCutoff = ResolveSettledCutoff(plan);
        var deleted = await SqliteAdapter.ReturningAsync(
            conn,
            tx,
            CompactionDeleteSql,
            CompactionParameters(horizon, settledHorizon, plan, liveCutoff, settledCutoff, [("@seqs", sequenceJson), ("@node", nodeId)]),
            static reader => (Seq: reader.GetInt64(0), Kind: reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        var removed = deleted switch
        {
            IReadOnlyList<(long Seq, string Kind)> rows => rows,
            SqliteUniqueViolation => null,
            SqliteForeignKeyViolation => null,
            SqliteConstraintViolation => null,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (removed is null)
        {
            return deleted switch
            {
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<(long Seq, string Kind)> => new StorageFailure("Op-log compaction returned no rows."),
            };
        }

        var max = 0L;
        var maxQueue = 0L;
        for (var i = 0; i < removed.Count; i++)
        {
            max = Math.Max(max, removed[i].Seq);
            if (string.Equals(removed[i].Kind, OpLogKinds.Queue, StringComparison.Ordinal))
            {
                maxQueue = Math.Max(maxQueue, removed[i].Seq);
            }
        }

        if (max > 0)
        {
            var raised = await SqliteAdapter.ExecuteAsync(conn, tx, RaiseCompactedThroughSql, [("@key", CompactedThroughMetaKey), ("@seq", max)], cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(raised) is { } failure)
            {
                return failure;
            }
        }

        if (maxQueue > 0)
        {
            var raisedQueue = await SqliteAdapter.ExecuteAsync(conn, tx, RaiseCompactedThroughSql, [("@key", QueueCompactedThroughMetaKey), ("@seq", maxQueue)], cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(raisedQueue) is { } queueFailure)
            {
                return queueFailure;
            }
        }

        return new CompactionBatch(removed.Count, max, TimeSpan.Zero);
    }

    private static OpLogCompactionOutcome MapBatchStop(CompactionBatchOutcome outcome) => outcome switch
    {
        OpLogCompactionCold cold => cold,
        OpLogEpochMoved moved => moved,
        StorageFailure failure => failure,
        CompactionBatch => new StorageFailure("Unexpected compaction batch outcome."),
    };
}
