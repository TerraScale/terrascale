using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal sealed class PendingGroupWrite(bool isUpdate, string collectionName, string? id, JsonElement payload)
{
    private int _state;

    public readonly bool IsUpdate = isUpdate;
    public readonly string CollectionName = collectionName;
    public readonly string? Id = id;
    public readonly JsonElement Payload = payload;
    public readonly TaskCompletionSource<WriteDocumentOutcome?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool TryClaimForExecution() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;

    public void CancelToSlowPath()
    {
        if (Interlocked.CompareExchange(ref _state, 2, 0) == 0) { Completion.TrySetResult(null); }
    }

    public void AbortClaimedToSlowPath() => Completion.TrySetResult(null);

    public void Complete(WriteDocumentOutcome outcome) => Completion.TrySetResult(outcome);
}

public sealed partial class DocumentEngine
{
    private readonly record struct GroupCompletion(PendingGroupWrite Item, WriteDocumentOutcome Outcome);

    private const int MaxGroupCommitBatch = 32;
    private const string GroupSavepointSql = "SAVEPOINT _ts_gc;";
    private const string GroupReleaseSavepointSql = "RELEASE _ts_gc;";
    private const string GroupRollbackSavepointSql = "ROLLBACK TO _ts_gc; RELEASE _ts_gc;";

    private bool TryInsertDocumentFastOrGroup(
        string databaseKey, string collectionName, JsonElement payload, string? explicitId,
        CancellationToken cancellationToken, out ValueTask<WriteDocumentOutcome> task)
    {
        if (_gates.TryAcquireFast(databaseKey, out var fastGate))
        {
            DbLeaseSlot? releaseSlot = null;
            List<GroupCompletion>? deferred = null;
            var faulted = false;
            try
            {
                using (fastGate)
                {
                    if (TryRentFastRawHandle(databaseKey, out var hot))
                    {
                        using (hot)
                        {
                            if (hot.Slot.Catalog is { } fastCatalog)
                            {
                                if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled))
                                {
                                    task = ValueTask.FromResult<WriteDocumentOutcome>(new CollectionNotFound(collectionName));
                                    return true;
                                }

                                var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                                var hasEpoch = TryGetCachedLocalEpoch(hot.Slot, databaseKey, collectionName, out var cachedEpoch);
                                if (hasEpoch || !opLogEnabled)
                                {
                                    releaseSlot = hot.Slot;
                                    var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                                    hot.Slot.EnterGroupLeader();
                                    try
                                    {
                                        var leaderOutcome = InsertAndCommitOrCoalesceRaw(
                                            hot.Handle, hot.State, hot.Slot, databaseKey, fastCompiled, payload, explicitId,
                                            epoch, opLogEnabled, ref deferred, cancellationToken);
                                        FlushDeferredGroupCompletions(deferred);
                                        deferred?.Clear();
                                        DrainGroupBatchesRaw(hot.Handle, hot.State, hot.Slot, databaseKey, opLogEnabled, exitLeaderAfterFirstBatch: true, ref deferred);
                                        task = ValueTask.FromResult(leaderOutcome);
                                        return true;
                                    }
                                    catch
                                    {
                                        faulted = true;
                                        hot.Slot.ExitGroupLeader();
                                        throw;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                FinishLeaderSession(databaseKey, releaseSlot, faulted, deferred);
            }

            task = default;
            return false;
        }

        if (!cancellationToken.CanBeCanceled
            && !cancellationToken.IsCancellationRequested
            && Identifiers.IsValidDatabaseKey(databaseKey)
            && _hot.Peek(databaseKey) is { State: HotState.Hot, Catalog: { } hotCat } slot
            && hotCat.TryGetCollection(collectionName, out var fastCol)
            && fastCol.Schema.Mode != CollectionMode.Schemaless
            && (!fastCol.HasUniqueGroups || slot.DisplacedUniquesState == 1)
            && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _)))
        {
            var pending = new PendingGroupWrite(isUpdate: false, collectionName, explicitId, payload);
            slot.GroupWrites.Enqueue(pending);
            TryPromoteOrCancelWaiter(slot, databaseKey, pending);
            task = AwaitGroupOrSlowInsert(pending, databaseKey, collectionName, payload, explicitId, cancellationToken);
            return true;
        }

        task = default;
        return false;
    }

    private bool TryUpdateDocumentFastOrGroup(
        string databaseKey, string collectionName, string id, JsonElement payload,
        CancellationToken cancellationToken, out ValueTask<WriteDocumentOutcome> task)
    {
        if (CheckPayloadText(payload) is not null) { task = default; return false; }

        if (_gates.TryAcquireFast(databaseKey, out var fastGate))
        {
            DbLeaseSlot? releaseSlot = null;
            List<GroupCompletion>? deferred = null;
            var faulted = false;
            try
            {
                using (fastGate)
                {
                    if (TryRentFastRawHandle(databaseKey, out var hot))
                    {
                        using (hot)
                        {
                            if (hot.Slot.Catalog is { } fastCatalog)
                            {
                                if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled))
                                {
                                    task = ValueTask.FromResult<WriteDocumentOutcome>(new CollectionNotFound(collectionName));
                                    return true;
                                }

                                if (fastCompiled.Schema.Mode != CollectionMode.Schemaless
                                    && (!fastCompiled.HasUniqueGroups || hot.Slot.DisplacedUniquesState == 1)
                                    && TryCompileFastDirectPatch(fastCompiled, payload, out var fastPatch))
                                {
                                    var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                                    var hasEpoch = TryGetCachedLocalEpoch(hot.Slot, databaseKey, collectionName, out var cachedEpoch);
                                    if (hasEpoch || !opLogEnabled)
                                    {
                                        releaseSlot = hot.Slot;
                                        var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                                        hot.Slot.EnterGroupLeader();
                                        try
                                        {
                                            var leaderOutcome = UpdateDirectAndCommitOrCoalesceRaw(
                                                hot.Handle, hot.State, hot.Slot, databaseKey, fastCompiled, id, ref fastPatch,
                                                epoch, opLogEnabled, ref deferred, cancellationToken);
                                            FlushDeferredGroupCompletions(deferred);
                                            deferred?.Clear();
                                            DrainGroupBatchesRaw(hot.Handle, hot.State, hot.Slot, databaseKey, opLogEnabled, exitLeaderAfterFirstBatch: true, ref deferred);
                                            task = ValueTask.FromResult(leaderOutcome);
                                            return true;
                                        }
                                        catch
                                        {
                                            faulted = true;
                                            hot.Slot.ExitGroupLeader();
                                            throw;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                FinishLeaderSession(databaseKey, releaseSlot, faulted, deferred);
            }

            task = default;
            return false;
        }

        if (!cancellationToken.CanBeCanceled
            && !cancellationToken.IsCancellationRequested
            && Identifiers.IsValidDatabaseKey(databaseKey)
            && _hot.Peek(databaseKey) is { State: HotState.Hot, Catalog: { } hotCat } slot
            && hotCat.TryGetCollection(collectionName, out var fastCol)
            && fastCol.Schema.Mode != CollectionMode.Schemaless
            && (!fastCol.HasUniqueGroups || slot.DisplacedUniquesState == 1)
            && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _))
            && TryCompileFastDirectPatch(fastCol, payload, out _))
        {
            var pending = new PendingGroupWrite(isUpdate: true, collectionName, id, payload);
            slot.GroupWrites.Enqueue(pending);
            TryPromoteOrCancelWaiter(slot, databaseKey, pending);
            task = AwaitGroupOrSlowUpdate(pending, databaseKey, collectionName, id, payload, cancellationToken);
            return true;
        }

        task = default;
        return false;
    }

    private void FinishLeaderSession(string databaseKey, DbLeaseSlot? releaseSlot, bool faulted, List<GroupCompletion>? deferred)
    {
        try
        {
            if (releaseSlot is not null)
            {
                if (faulted) { releaseSlot.CancelPendingGroupWrites(); }
                else { DrainOrphanedGroupWrites(databaseKey, releaseSlot); }
            }
        }
        finally
        {
            FlushDeferredGroupCompletions(deferred);
        }
    }

    private void TryPromoteOrCancelWaiter(DbLeaseSlot slot, string databaseKey, PendingGroupWrite pending)
    {
        Thread.MemoryBarrier();
        if (slot.IsGroupLeaderActive) { return; }

        if (_gates.TryAcquireFast(databaseKey, out var promotedGate))
        {
            DrainGroupWritesUnderGateCore(promotedGate, databaseKey, slot);
            DrainOrphanedGroupWrites(databaseKey, slot);
            return;
        }

        Thread.MemoryBarrier();
        if (!slot.IsGroupLeaderActive) { pending.CancelToSlowPath(); }
    }

    private void DrainOrphanedGroupWrites(string databaseKey, DbLeaseSlot slot)
    {
        for (var attempt = 0; attempt < 2 && !slot.GroupWrites.IsEmpty; attempt++)
        {
            if (_gates.TryAcquireFast(databaseKey, out var retryGate))
            {
                DrainGroupWritesUnderGateCore(retryGate, databaseKey, slot);
                continue;
            }

            if (!slot.IsGroupLeaderActive) { slot.CancelPendingGroupWrites(); }
            return;
        }

        if (!slot.GroupWrites.IsEmpty && !slot.IsGroupLeaderActive) { slot.CancelPendingGroupWrites(); }
    }

    private void DrainGroupWritesUnderGateCore(KeyedGatePool.FastGateLease gate, string databaseKey, DbLeaseSlot slot)
    {
        List<GroupCompletion>? deferred = null;
        var faulted = false;
        var drained = false;
        try
        {
            using (gate)
            {
                if (TryRentFastRawHandle(databaseKey, out var hot))
                {
                    using (hot)
                    {
                        if (ReferenceEquals(hot.Slot, slot) && hot.Slot.Catalog is not null)
                        {
                            drained = true;
                            var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                            hot.Slot.EnterGroupLeader();
                            try
                            {
                                DrainGroupBatchesRaw(hot.Handle, hot.State, hot.Slot, databaseKey, opLogEnabled, exitLeaderAfterFirstBatch: true, ref deferred);
                            }
                            catch
                            {
                                faulted = true;
                                hot.Slot.ExitGroupLeader();
                                throw;
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            try
            {
                if (faulted || !drained) { slot.CancelPendingGroupWrites(); }
            }
            finally
            {
                FlushDeferredGroupCompletions(deferred);
            }
        }
    }

    private WriteDocumentOutcome InsertAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        JsonElement payload, string? explicitId, CollectionEpoch epoch, bool opLogEnabled,
        ref List<GroupCompletion>? deferred, CancellationToken cancellationToken)
    {
        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId)) { return new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$."); }
        if (CheckPayloadText(payload) is { } badText) { return badText; }

        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider);
        if (preparedOutcome is DocumentValidationError invalid) { return new EngineValidationFailure(invalid.Message); }

        var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
        if (CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul) { return nul; }
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { return refused; }

        var committed = false;
        List<GroupCompletion>? batchCommitted = null;
        PendingGroupWrite? inFlightItem = null;
        try
        {
            var utcNow = timeProvider.GetUtcNow();
            var now = QueryCompiler.FormatTimestamp(utcNow);
            var writeOutcome = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, now, cancellationToken);
            if (writeOutcome is not StoredDocument doc) { return writeOutcome; }

            var opOutcome = DocumentWriteOp(OpLogKinds.DocumentInsert, compiled.Schema.Name, doc, now, now);
            if (opOutcome is not PendingOp pendingOp)
            {
                return opOutcome switch
                {
                    EngineValidationFailure tooLarge => tooLarge,
                    PendingOp => new StorageFailure("Unexpected write op state."),
                };
            }

            if (slot.GroupWrites.IsEmpty)
            {
                var commitOutcome = CommitSingleWriteRaw(db, state, slot, databaseKey, pendingOp, epoch, now, cancellationToken);
                if (commitOutcome is int) { committed = true; return doc; }
                return MapWriteError(commitOutcome);
            }

            return CoalesceAndCommitLeaderBatchRaw(
                db, state, slot, databaseKey, doc, pendingOp, epoch, opLogEnabled, utcNow, now,
                ref deferred, out batchCommitted, ref inFlightItem, out committed, cancellationToken);
        }
        finally
        {
            if (!committed)
            {
                inFlightItem?.AbortClaimedToSlowPath();
                AbortUncommittedBatch(batchCommitted);
                SqliteRaw.RollbackQuietlyRaw(db, state);
            }
        }
    }

    private WriteDocumentOutcome UpdateDirectAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        string id, ref FastTypedPatch fastPatch, CollectionEpoch epoch, bool opLogEnabled,
        ref List<GroupCompletion>? deferred, CancellationToken cancellationToken)
    {
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { return refused; }

        var committed = false;
        List<GroupCompletion>? batchCommitted = null;
        PendingGroupWrite? inFlightItem = null;
        try
        {
            var utcNow = timeProvider.GetUtcNow();
            var now = QueryCompiler.FormatTimestamp(utcNow);
            var writeOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, ref fastPatch, now, out var createdAtText, cancellationToken);
            if (writeOutcome is not StoredDocument doc) { return writeOutcome; }

            var opOutcome = DocumentWriteOp(OpLogKinds.DocumentUpdate, compiled.Schema.Name, doc, createdAtText, now);
            if (opOutcome is not PendingOp pendingOp)
            {
                return opOutcome switch
                {
                    EngineValidationFailure tooLarge => tooLarge,
                    PendingOp => new StorageFailure("Unexpected write op state."),
                };
            }

            if (slot.GroupWrites.IsEmpty)
            {
                var commitOutcome = CommitSingleWriteRaw(db, state, slot, databaseKey, pendingOp, epoch, now, cancellationToken);
                if (commitOutcome is int) { committed = true; return doc; }
                return MapWriteError(commitOutcome);
            }

            return CoalesceAndCommitLeaderBatchRaw(
                db, state, slot, databaseKey, doc, pendingOp, epoch, opLogEnabled, utcNow, now,
                ref deferred, out batchCommitted, ref inFlightItem, out committed, cancellationToken);
        }
        finally
        {
            if (!committed)
            {
                inFlightItem?.AbortClaimedToSlowPath();
                AbortUncommittedBatch(batchCommitted);
                SqliteRaw.RollbackQuietlyRaw(db, state);
            }
        }
    }

    private WriteDocumentOutcome CoalesceAndCommitLeaderBatchRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        StoredDocument leaderDoc, PendingOp leaderOp, CollectionEpoch leaderEpoch, bool opLogEnabled,
        DateTimeOffset utcNow, string now, ref List<GroupCompletion>? deferred,
        out List<GroupCompletion> batchCommitted, ref PendingGroupWrite? inFlightItem,
        out bool committed, CancellationToken cancellationToken)
    {
        committed = false;
        var pendingOps = new List<PendingOp>(MaxGroupCommitBatch);
        var opEpochs = new List<CollectionEpoch>(MaxGroupCommitBatch);
        batchCommitted = new List<GroupCompletion>(MaxGroupCommitBatch - 1);
        var sameEpoch = true;
        AddBatchOp(pendingOps, opEpochs, ref sameEpoch, leaderOp, leaderEpoch);

        var drained = 0;
        var txHealthy = true;
        while (txHealthy && drained < MaxGroupCommitBatch - 1 && slot.GroupWrites.TryDequeue(out var next))
        {
            if (!next.TryClaimForExecution()) { continue; }
            inFlightItem = next;
            txHealthy = ExecuteDrainedGroupWrite(
                db, state, slot, databaseKey, next, opLogEnabled, utcNow, now,
                pendingOps, opEpochs, ref sameEpoch, batchCommitted, ref deferred);
            inFlightItem = null;
            drained++;
        }

        var commitOutcome = pendingOps.Count == 1
            ? CommitSingleWriteRaw(db, state, slot, databaseKey, pendingOps[0], opEpochs[0], now, cancellationToken)
            : CommitBatchWriteRaw(db, state, slot, databaseKey, pendingOps, sameEpoch ? opEpochs[0] : CollectionEpoch.None, sameEpoch ? null : opEpochs, now, cancellationToken);

        if (commitOutcome is int)
        {
            committed = true;
            AppendBatchCompletions(ref deferred, batchCommitted);
            batchCommitted.Clear();
            return leaderDoc;
        }

        var commitErr = MapWriteError(commitOutcome);
        AppendBatchErrorCompletions(ref deferred, batchCommitted, commitErr);
        batchCommitted.Clear();
        return commitErr;
    }

    private void DrainGroupBatchesRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        bool opLogEnabled, bool exitLeaderAfterFirstBatch, ref List<GroupCompletion>? deferred)
    {
        var leaderExited = !exitLeaderAfterFirstBatch;
        var batches = 0;
        while (true)
        {
            if (slot.GroupWrites.IsEmpty)
            {
                if (!leaderExited)
                {
                    slot.ExitGroupLeader();
                    leaderExited = true;
                    if (!slot.GroupWrites.IsEmpty) { continue; }
                }

                return;
            }

            if (slot.State != HotState.Hot || slot.Catalog is null)
            {
                if (!leaderExited) { slot.ExitGroupLeader(); }
                slot.CancelPendingGroupWrites();
                return;
            }

            PendingGroupWrite? firstClaimed = null;
            while (slot.GroupWrites.TryDequeue(out var candidate))
            {
                if (candidate.TryClaimForExecution()) { firstClaimed = candidate; break; }
            }

            if (firstClaimed is null)
            {
                if (!leaderExited)
                {
                    slot.ExitGroupLeader();
                    leaderExited = true;
                    if (!slot.GroupWrites.IsEmpty) { continue; }
                }

                return;
            }

            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out _))
            {
                if (!leaderExited) { slot.ExitGroupLeader(); }
                firstClaimed.AbortClaimedToSlowPath();
                slot.CancelPendingGroupWrites();
                return;
            }

            var pendingOps = new List<PendingOp>(MaxGroupCommitBatch);
            var opEpochs = new List<CollectionEpoch>(MaxGroupCommitBatch);
            var batchCommitted = new List<GroupCompletion>(MaxGroupCommitBatch);
            var sameEpoch = true;
            var committed = false;
            PendingGroupWrite? inFlightItem = firstClaimed;
            try
            {
                var utcNow = timeProvider.GetUtcNow();
                var now = QueryCompiler.FormatTimestamp(utcNow);
                var txHealthy = ExecuteDrainedGroupWrite(
                    db, state, slot, databaseKey, firstClaimed, opLogEnabled, utcNow, now,
                    pendingOps, opEpochs, ref sameEpoch, batchCommitted, ref deferred);
                inFlightItem = null;

                var count = 1;
                while (txHealthy && count < MaxGroupCommitBatch && slot.GroupWrites.TryDequeue(out var next))
                {
                    if (!next.TryClaimForExecution()) { continue; }
                    inFlightItem = next;
                    txHealthy = ExecuteDrainedGroupWrite(
                        db, state, slot, databaseKey, next, opLogEnabled, utcNow, now,
                        pendingOps, opEpochs, ref sameEpoch, batchCommitted, ref deferred);
                    inFlightItem = null;
                    count++;
                }

                if (pendingOps.Count == 0)
                {
                    SqliteRaw.RollbackQuietlyRaw(db, state);
                    committed = true;
                    if (!txHealthy)
                    {
                        if (!leaderExited) { slot.ExitGroupLeader(); }
                        slot.CancelPendingGroupWrites();
                        return;
                    }
                }
                else
                {
                    var commitOutcome = pendingOps.Count == 1
                        ? CommitSingleWriteRaw(db, state, slot, databaseKey, pendingOps[0], opEpochs[0], now, CancellationToken.None)
                        : CommitBatchWriteRaw(db, state, slot, databaseKey, pendingOps, sameEpoch ? opEpochs[0] : CollectionEpoch.None, sameEpoch ? null : opEpochs, now, CancellationToken.None);

                    if (commitOutcome is int)
                    {
                        committed = true;
                        FlushDeferredGroupCompletions(batchCommitted);
                        batchCommitted.Clear();
                        FlushDeferredGroupCompletions(deferred);
                        deferred?.Clear();
                    }
                    else
                    {
                        var commitErr = MapWriteError(commitOutcome);
                        AppendBatchErrorCompletions(ref deferred, batchCommitted, commitErr);
                        batchCommitted.Clear();
                        if (!txHealthy)
                        {
                            if (!leaderExited) { slot.ExitGroupLeader(); }
                            slot.CancelPendingGroupWrites();
                            return;
                        }
                    }
                }
            }
            finally
            {
                if (!committed)
                {
                    inFlightItem?.AbortClaimedToSlowPath();
                    AbortUncommittedBatch(batchCommitted);
                    SqliteRaw.RollbackQuietlyRaw(db, state);
                }
            }

            if (!leaderExited && ++batches >= 8) { slot.ExitGroupLeader(); leaderExited = true; }
        }
    }

    private bool ExecuteDrainedGroupWrite(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, PendingGroupWrite item,
        bool opLogEnabled, DateTimeOffset utcNow, string now, List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs,
        ref bool sameEpoch, List<GroupCompletion> batchCommitted, ref List<GroupCompletion>? deferred)
    {
        if (slot.State != HotState.Hot || slot.Catalog is not { } catalog || !catalog.TryGetCollection(item.CollectionName, out var compiled))
        {
            item.AbortClaimedToSlowPath();
            return true;
        }

        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, item.CollectionName, out var cachedEpoch);
        if (!hasEpoch && opLogEnabled) { item.AbortClaimedToSlowPath(); return true; }
        var itemEpoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;

        if (!item.IsUpdate)
        {
            if (item.Id is not null && !Identifiers.IsValidDocumentId(item.Id))
            {
                AddDeferredCompletion(ref deferred, item, new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$."));
                return true;
            }
            if (CheckPayloadText(item.Payload) is { } badText) { AddDeferredCompletion(ref deferred, item, badText); return true; }

            var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, item.Id, item.Payload, isPartialUpdate: false, existingData: null, timeProvider);
            if (preparedOutcome is DocumentValidationError invalid) { AddDeferredCompletion(ref deferred, item, new EngineValidationFailure(invalid.Message)); return true; }

            var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
            if (CheckTypedText(compiled.Schema, item.Payload, partial: false, prepared) is { } nul) { AddDeferredCompletion(ref deferred, item, nul); return true; }
            if (raw.sqlite3_exec(db, GroupSavepointSql) != raw.SQLITE_OK) { item.AbortClaimedToSlowPath(); return false; }

            var writeOutcome = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, now, CancellationToken.None);
            return RecordDrainedOutcome(
                db, compiled, item, OpLogKinds.DocumentInsert, writeOutcome, now, now, itemEpoch,
                pendingOps, opEpochs, ref sameEpoch, batchCommitted, ref deferred);
        }

        if (item.Id is not { } docId
            || compiled.Schema.Mode == CollectionMode.Schemaless
            || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1)
            || CheckPayloadText(item.Payload) is not null
            || !TryCompileFastDirectPatch(compiled, item.Payload, out var fastPatch))
        {
            item.AbortClaimedToSlowPath();
            return true;
        }

        if (raw.sqlite3_exec(db, GroupSavepointSql) != raw.SQLITE_OK) { item.AbortClaimedToSlowPath(); return false; }

        var updateOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, docId, ref fastPatch, now, out var createdAtText, CancellationToken.None);
        return RecordDrainedOutcome(
            db, compiled, item, OpLogKinds.DocumentUpdate, updateOutcome, createdAtText, now, itemEpoch,
            pendingOps, opEpochs, ref sameEpoch, batchCommitted, ref deferred);
    }

    private bool RecordDrainedOutcome(
        sqlite3 db, CompiledCollection compiled, PendingGroupWrite item, string opKind,
        WriteDocumentOutcome writeOutcome, string createdAt, string updatedAt, CollectionEpoch itemEpoch,
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs, ref bool sameEpoch,
        List<GroupCompletion> batchCommitted, ref List<GroupCompletion>? deferred)
    {
        if (writeOutcome is StoredDocument doc)
        {
            var opOutcome = DocumentWriteOp(opKind, compiled.Schema.Name, doc, createdAt, updatedAt);
            if (opOutcome is PendingOp pendingOp)
            {
                if (raw.sqlite3_exec(db, GroupReleaseSavepointSql) != raw.SQLITE_OK)
                {
                    raw.sqlite3_exec(db, GroupRollbackSavepointSql);
                    item.AbortClaimedToSlowPath();
                    return false;
                }

                AddBatchOp(pendingOps, opEpochs, ref sameEpoch, pendingOp, itemEpoch);
                batchCommitted.Add(new GroupCompletion(item, doc));
                return true;
            }

            WriteDocumentOutcome opError = opOutcome switch
            {
                EngineValidationFailure tooLarge => tooLarge,
                PendingOp => new StorageFailure("Unexpected write op state."),
            };
            if (raw.sqlite3_exec(db, GroupRollbackSavepointSql) != raw.SQLITE_OK) { item.AbortClaimedToSlowPath(); return false; }
            AddDeferredCompletion(ref deferred, item, opError);
            return true;
        }

        if (raw.sqlite3_exec(db, GroupRollbackSavepointSql) != raw.SQLITE_OK) { item.AbortClaimedToSlowPath(); return false; }
        AddDeferredCompletion(ref deferred, item, writeOutcome);
        return true;
    }

    private ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowInsert(
        PendingGroupWrite pending, string databaseKey, string collectionName, JsonElement payload,
        string? explicitId, CancellationToken cancellationToken)
    {
        var completionTask = pending.Completion.Task;
        if (completionTask.IsCompletedSuccessfully)
        {
            return completionTask.Result is { } done
                ? ValueTask.FromResult(done)
                : InsertDocumentSlowAsync(databaseKey, collectionName, payload, explicitId, cancellationToken);
        }

        return AwaitGroupOrSlowInsertAsync(completionTask, databaseKey, collectionName, payload, explicitId, cancellationToken);
    }

    private async ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowInsertAsync(
        Task<WriteDocumentOutcome?> completionTask, string databaseKey, string collectionName, JsonElement payload,
        string? explicitId, CancellationToken cancellationToken)
    {
        var outcome = await completionTask.ConfigureAwait(false);
        return outcome ?? await InsertDocumentSlowAsync(databaseKey, collectionName, payload, explicitId, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowUpdate(
        PendingGroupWrite pending, string databaseKey, string collectionName, string id,
        JsonElement payload, CancellationToken cancellationToken)
    {
        var completionTask = pending.Completion.Task;
        if (completionTask.IsCompletedSuccessfully)
        {
            return completionTask.Result is { } done
                ? ValueTask.FromResult(done)
                : UpdateDocumentSlowAsync(databaseKey, collectionName, id, payload, partial: true, cancellationToken);
        }

        return AwaitGroupOrSlowUpdateAsync(completionTask, databaseKey, collectionName, id, payload, cancellationToken);
    }

    private async ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowUpdateAsync(
        Task<WriteDocumentOutcome?> completionTask, string databaseKey, string collectionName, string id,
        JsonElement payload, CancellationToken cancellationToken)
    {
        var outcome = await completionTask.ConfigureAwait(false);
        return outcome ?? await UpdateDocumentSlowAsync(databaseKey, collectionName, id, payload, partial: true, cancellationToken).ConfigureAwait(false);
    }

    private static void AddBatchOp(
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs, ref bool sameEpoch,
        PendingOp pendingOp, CollectionEpoch itemEpoch)
    {
        if (opEpochs.Count > 0 && opEpochs[0] != itemEpoch) { sameEpoch = false; }
        pendingOps.Add(pendingOp);
        opEpochs.Add(itemEpoch);
    }

    private static void AddDeferredCompletion(ref List<GroupCompletion>? deferred, PendingGroupWrite item, WriteDocumentOutcome outcome)
    {
        deferred ??= new List<GroupCompletion>(MaxGroupCommitBatch);
        deferred.Add(new GroupCompletion(item, outcome));
    }

    private static void AppendBatchCompletions(ref List<GroupCompletion>? deferred, List<GroupCompletion> batchCommitted)
    {
        if (batchCommitted.Count == 0) { return; }
        deferred ??= new List<GroupCompletion>(batchCommitted.Count);
        deferred.AddRange(batchCommitted);
    }

    private static void AppendBatchErrorCompletions(
        ref List<GroupCompletion>? deferred, List<GroupCompletion> batchCommitted, WriteDocumentOutcome errorOutcome)
    {
        if (batchCommitted.Count == 0) { return; }
        deferred ??= new List<GroupCompletion>(batchCommitted.Count);
        for (var i = 0; i < batchCommitted.Count; i++) { deferred.Add(new GroupCompletion(batchCommitted[i].Item, errorOutcome)); }
    }

    private static void AbortUncommittedBatch(List<GroupCompletion>? batchCommitted)
    {
        if (batchCommitted is null) { return; }
        for (var i = 0; i < batchCommitted.Count; i++) { batchCommitted[i].Item.AbortClaimedToSlowPath(); }
    }

    private static void FlushDeferredGroupCompletions(List<GroupCompletion>? deferred)
    {
        if (deferred is null) { return; }
        for (var i = 0; i < deferred.Count; i++) { deferred[i].Item.Complete(deferred[i].Outcome); }
    }
}
