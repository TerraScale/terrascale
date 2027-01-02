using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxLaneRound = 64;
    private const int MaxLaneRoundBytes = 4 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, QueueLane> _queueLanes = new(StringComparer.Ordinal);

    private Action<string, CausalBookmark>? _queueCommitShared;

    public void SetSharedQueueCommitListener(Action<string, CausalBookmark>? listener) => Volatile.Write(ref _queueCommitShared, listener);

    private sealed class QueueLane
    {
        public readonly Lock Gate = new();
        public List<QueueLaneWork> Waiting = [];
        public bool Running;
        public bool Retired;
    }

    private abstract class QueueLaneWork(CancellationToken cancellationToken)
    {
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public ExecutionContext? Caller { get; } = ExecutionContext.Capture();
        public CausalBookmark? Bookmark { get; set; }
        public abstract bool Answered { get; }
        public abstract bool Run(in QueueStore store, List<PendingOp>? pending, out bool mutated);
        public abstract void Fail(StorageFailure failure);
        public abstract void Complete();
        public abstract void Cancel();
        public abstract ValueTask RunAloneAsync(DocumentEngine engine, string databaseKey);
    }

    private sealed class QueueLaneWork<TOutcome>(
        QueueActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        CancellationToken cancellationToken) : QueueLaneWork(cancellationToken)
    {
        private readonly TaskCompletionSource<TOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TOutcome _outcome = default!;

        public Task<TOutcome> Outcome => _completion.Task;

        public override bool Answered => _completion.Task.IsCompleted;

        public override bool Run(in QueueStore store, List<PendingOp>? pending, out bool mutated)
        {
            StorageFailure? broken = null;
            _outcome = ExecuteQueueActionStore(in store, action, failure => { broken = failure; return fromStorageFailure(failure); }, fromQueueFailure, pending, out mutated);
            return broken is null && !(mutated && isFailure(_outcome));
        }

        public override void Fail(StorageFailure failure) => _completion.TrySetResult(fromStorageFailure(failure));

        public override void Complete() => _completion.TrySetResult(_outcome);

        public override void Cancel() => _completion.TrySetCanceled(CancellationToken);

        public override ValueTask RunAloneAsync(DocumentEngine engine, string databaseKey)
        {
            if (Caller is not { } caller)
            {
                return new ValueTask(RunAloneCoreAsync(engine, databaseKey));
            }

            Task? running = null;
            ExecutionContext.Run(caller, _ => running = RunAloneCoreAsync(engine, databaseKey), null);
            return new ValueTask(running!);
        }

        private async Task RunAloneCoreAsync(DocumentEngine engine, string databaseKey)
        {
            try
            {
                _completion.TrySetResult(await engine.RunQueueActionSlowAsync(databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, CancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) { Cancel(); }
            catch (Exception ex) { _completion.TrySetException(ex); }
        }
    }

    private async ValueTask<TOutcome> RunInQueueLaneAsync<TOutcome>(
        string databaseKey,
        QueueActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        CancellationToken cancellationToken)
    {
        if (NeedsStrongPath(databaseKey))
        {
            return await RunQueueActionSlowAsync(databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, cancellationToken).ConfigureAwait(false);
        }

        var work = new QueueLaneWork<TOutcome>(action, isFailure, fromStorageFailure, fromQueueFailure, cancellationToken);
        JoinQueueLane(databaseKey, work);
        var outcome = await work.Outcome.ConfigureAwait(false);
        if (work.Bookmark is { } bookmark)
        {
            Volatile.Read(ref _queueCommitShared)?.Invoke(databaseKey, bookmark);
        }

        return outcome;
    }

    private void JoinQueueLane(string databaseKey, QueueLaneWork work)
    {
        while (true)
        {
            var lane = _queueLanes.GetOrAdd(databaseKey, static _ => new QueueLane());
            lock (lane.Gate)
            {
                if (lane.Retired)
                {
                    continue;
                }

                lane.Waiting.Add(work);
                if (lane.Running)
                {
                    return;
                }

                lane.Running = true;
            }

            ThreadPool.UnsafeQueueUserWorkItem(static state => _ = state.Engine.DrainQueueLaneAsync(state.Key, state.Lane), (Engine: this, Key: databaseKey, Lane: lane), preferLocal: true);
            return;
        }
    }

    private async Task DrainQueueLaneAsync(string databaseKey, QueueLane lane)
    {
        var round = new List<QueueLaneWork>(8);
        while (true)
        {
            round.Clear();
            var ran = false;
            try
            {
                var gate = await _gates.AcquireAsync(databaseKey, CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (!TakeQueueRound(databaseKey, lane, round))
                    {
                        return;
                    }

                    ran = TryRunQueueRound(databaseKey, round, gate);
                }
                finally { gate.Dispose(); }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ran = false;
                if (round.Count == 0)
                {
                    lock (lane.Gate) { round.AddRange(lane.Waiting); lane.Waiting.Clear(); }
                }
            }

            if (!ran)
            {
                for (var i = 0; i < round.Count; i++)
                {
                    if (round[i].Answered) { continue; }
                    await round[i].RunAloneAsync(this, databaseKey).ConfigureAwait(false);
                }
            }
        }
    }

    private bool TakeQueueRound(string databaseKey, QueueLane lane, List<QueueLaneWork> round)
    {
        lock (lane.Gate)
        {
            if (lane.Waiting.Count == 0)
            {
                lane.Running = false;
                lane.Retired = true;
                _queueLanes.TryRemove(new KeyValuePair<string, QueueLane>(databaseKey, lane));
                return false;
            }

            var count = Math.Min(lane.Waiting.Count, MaxLaneRound);
            round.AddRange(lane.Waiting.GetRange(0, count));
            lane.Waiting.RemoveRange(0, count);
            return true;
        }
    }

    private bool TryRunQueueRound(string databaseKey, List<QueueLaneWork> round, GateLease gate)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null)
        {
            return false;
        }

        var deferredCommits = default(DeferredCommitBuffer);
        var done = 0;
        var finished = false;
        try
        {
            try { finished = TryCommitQueueRound(slot, databaseKey, round, ref deferredCommits, out done); }
            finally { slot.ExitReader(); if (finished) { gate.Dispose(); } }
        }
        finally
        {
            try { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
            finally
            {
                for (var i = 0; finished && i < done; i++)
                {
                    round[i].Complete();
                }
            }
        }

        return finished;
    }

    private bool TryCommitQueueRound(DbLeaseSlot slot, string databaseKey, List<QueueLaneWork> round, ref DeferredCommitBuffer deferredCommits, out int done)
    {
        done = 0;
        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, QueueOpCollection, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !_pendingRemoteDeletes.IsEmpty || !TryRentLocalRawWriter(slot, databaseKey, out var writer))
        {
            return false;
        }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out _))
            {
                return false;
            }

            var utcNow = timeProvider.GetUtcNow();
            var nowMs = utcNow.ToUnixTimeMilliseconds();
            var store = new QueueStore(db, state, nowMs, CompactStorageEnabled);
            var recordOps = opLogEnabled || HasLocalCommitListeners;
            var pending = recordOps ? RentQueuePendingOps() : null;
            var committed = false;
            var anyMutated = false;
            try
            {
                var bytes = 0;
                while (done < round.Count && (bytes < MaxLaneRoundBytes || done == 0))
                {
                    var work = round[done];
                    if (work.CancellationToken.IsCancellationRequested)
                    {
                        work.Cancel();
                        done++;
                        continue;
                    }

                    var before = pending?.Count ?? 0;
                    if (!work.Run(in store, pending, out var mutated))
                    {
                        return false;
                    }

                    anyMutated |= mutated;
                    for (var i = before; pending is not null && i < pending.Count; i++)
                    {
                        bytes += pending[i].PayloadUtf8?.Length ?? pending[i].Payload.Length;
                    }

                    done++;
                }

                if (!anyMutated)
                {
                    return ReturnUnfinished(databaseKey, round, done);
                }

                if (!AllMayCommit(databaseKey, round, done))
                {
                    FailRound(round, done, StorageFailure.Busy(QueueOwnerUnavailableDetail));
                    return ReturnUnfinished(databaseKey, round, done);
                }

                SqliteWriteOutcome commit;
                long seq = 0, hlc = 0;
                if (pending is { Count: > 0 })
                {
                    Span<byte> nowBuf = stackalloc byte[28];
                    var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                    var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                    var drain = EnterCaller(round[0]);
                    try { commit = CommitBatchWriteRaw(db, state, slot, databaseKey, pending, epoch, null, nowMs, nowUtf8, QueueCollectionUtf8, ref deferredCommits, out seq, out hlc, CancellationToken.None, checkQueueLease: true); }
                    finally { LeaveCaller(drain); }
                }
                else
                {
                    commit = SqliteRaw.CommitRaw(db, state);
                }

                if (commit is int)
                {
                    committed = true;
                    store.MarkCommitted();
                    if (pending is not { Count: > 0 }) { BumpDatabaseWriteEpoch(databaseKey); }
                    if (seq > 0)
                    {
                        var bookmark = new CausalBookmark(nodeId, seq, hlc);
                        for (var i = 0; i < done; i++) { round[i].Bookmark = bookmark; }
                    }
                }
                else
                {
                    FailRound(round, done, MapQueueActionCommitFailure(commit));
                }

                return ReturnUnfinished(databaseKey, round, done);
            }
            finally
            {
                if (pending is not null) { ReturnQueuePendingOps(pending); }
                if (!committed)
                {
                    SqliteRaw.RollbackQuietlyRaw(db, state);
                    if (store.MarkRolledBack()) { KeepQueueSchema(db, state, databaseKey); }
                }
            }
        }
    }

    private void KeepQueueSchema(sqlite3 db, RawHandleState? state, string databaseKey)
    {
        if (_pendingRemoteDeletes.ContainsKey(databaseKey) || !SqliteRaw.TryBeginImmediateRaw(db, state, out _)) { return; }
        var store = new QueueStore(db, state, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
        var kept = false;
        try
        {
            store.EnsureSchema();
            kept = SqliteRaw.CommitRaw(db, state) is int;
        }
        catch (SqliteException) { }
        finally
        {
            if (kept)
            {
                store.MarkCommitted();
                BumpDatabaseWriteEpoch(databaseKey);
            }
            else
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                store.MarkRolledBack();
            }
        }
    }

    private void KeepQueueSchema(SqliteConnection conn, in QueueStore store, string databaseKey)
    {
        if (!store.MarkRolledBack()) { return; }
        var db = SqliteRaw.GetHandle(conn);
        KeepQueueSchema(db, SqliteAdapter.GetPooledHandleState(db), databaseKey);
    }

    private bool AllMayCommit(string databaseKey, List<QueueLaneWork> round, int done)
    {
        for (var i = 0; i < done; i++)
        {
            var drain = EnterCaller(round[i]);
            try
            {
                if (!IsQueueCommitAllowed(databaseKey))
                {
                    return false;
                }
            }
            finally { LeaveCaller(drain); }
        }

        return true;
    }

    private static ExecutionContext? EnterCaller(QueueLaneWork work)
    {
        if (work.Caller is not { } caller)
        {
            return null;
        }

        var drain = ExecutionContext.Capture();
        ExecutionContext.Restore(caller);
        return drain;
    }

    private static void LeaveCaller(ExecutionContext? drain)
    {
        if (drain is not null)
        {
            ExecutionContext.Restore(drain);
        }
    }

    private static void FailRound(List<QueueLaneWork> round, int done, StorageFailure failure)
    {
        for (var i = 0; i < done; i++)
        {
            round[i].Fail(failure);
        }
    }

    private bool ReturnUnfinished(string databaseKey, List<QueueLaneWork> round, int done)
    {
        if (done < round.Count && _queueLanes.TryGetValue(databaseKey, out var lane))
        {
            lock (lane.Gate) { lane.Waiting.InsertRange(0, round.GetRange(done, round.Count - done)); }
        }

        return true;
    }
}
