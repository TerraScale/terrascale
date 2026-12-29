using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private sealed class PendingGroupUpdate(
        string collectionName, string id, JsonElement payload, int schemaVersion, CompiledCollection compiled, FastTypedPatch patch, CancellationToken cancellationToken, bool formatBookmark = false)
        : PendingGroupWrite(collectionName, id, payload, schemaVersion, compiled, cancellationToken, formatBookmark)
    {
        public FastTypedPatch Patch = patch;
    }

    private sealed class GroupBatchScratch
    {
        public readonly List<PendingOp> PendingOps = new(MaxGroupCommitBatch);
        public readonly List<CollectionEpoch> OpEpochs = new(MaxGroupCommitBatch);
        public readonly List<GroupCompletion> BatchCommitted = new(MaxGroupCommitBatch);
        public readonly List<GroupCompletion> BatchErrors = new(16);
        public readonly List<GroupCompletion> Deferred = new(MaxGroupCommitBatch);

        public void ResetBatch() { PendingOps.Clear(); OpEpochs.Clear(); BatchCommitted.Clear(); BatchErrors.Clear(); }
        public void ResetAll() { ResetBatch(); Deferred.Clear(); }
    }

    private readonly record struct GroupCompletion(PendingGroupWrite Item, WriteDocumentOutcome Outcome);

    private enum DrainedWriteStatus : byte { Ok, RollbackBatch, FatalStorage }

    private const int MaxGroupCommitBatch = 512;
    private const int GroupCoalesceTargetDepth = 32;
    private const long GroupPressureRecencyMs = 50;
    private static readonly long GroupCoalesceWindowTicks = Math.Max(1L, (Stopwatch.Frequency * 200L) / 1_000_000L);

    [ThreadStatic]
    private static GroupBatchScratch? s_groupScratch;

    public Action<string, string, long, long>? GroupCommitBookmarkObserver { get; set; }

    private static GroupBatchScratch RentGroupScratch()
    {
        var scratch = s_groupScratch;
        if (scratch is not null) { s_groupScratch = null; scratch.ResetAll(); return scratch; }
        return new GroupBatchScratch();
    }

    private static void ReturnGroupScratch(GroupBatchScratch scratch)
    {
        scratch.ResetAll();
        s_groupScratch = scratch;
    }

    private bool CanEnqueueNonUtf8GroupWaiter(string databaseKey) =>
        !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal)
        || !HasLocalCommitListeners
        || GroupCommitBookmarkObserver is not null;

    private bool TryRunLeaderUpdate(
        DbLeaseSlot slot, string databaseKey, string collectionName, CompiledCollection fastCompiled, string id, ref FastTypedPatch fastPatch, bool formatBookmark,
        ref DbLeaseSlot? releaseSlot, GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits, ref bool faulted, CancellationToken cancellationToken,
        out WriteDocumentOutcome leaderOutcome, out long leaderSeq, out long leaderHlc, out string? leaderFormattedBookmark)
    {
        leaderSeq = 0; leaderHlc = 0; leaderFormattedBookmark = null;
        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
        if ((hasEpoch || !opLogEnabled) && TryRentLocalRawWriter(slot, databaseKey, out var writer))
        {
            using (writer)
            {
                releaseSlot = slot;
                var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                slot.EnterGroupLeader();
                try
                {
                    leaderOutcome = UpdateDirectAndCommitOrCoalesceRaw(
                        writer.Handle, writer.State, slot, databaseKey, fastCompiled, id, ref fastPatch,
                        epoch, opLogEnabled, formatBookmark, scratch, ref deferredCommits, out var retryLeaderSlow, out var fatalRollback, out leaderSeq, out leaderHlc, out leaderFormattedBookmark, cancellationToken);
                    if (CompleteLeaderOrRetry(writer.Handle, writer.State, slot, databaseKey, opLogEnabled, retryLeaderSlow, fatalRollback, ref faulted, scratch, ref deferredCommits)) { return true; }
                }
                catch { faulted = true; slot.ExitGroupLeader(); throw; }
            }
        }
        leaderOutcome = default; return false;
    }

    private bool TryInsertDocumentFastOrGroup(
        string databaseKey, string collectionName, JsonElement payload, string? explicitId,
        CancellationToken cancellationToken, out ValueTask<WriteDocumentOutcome> task)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { task = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        var gateAcquired = pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate);

        if (gateAcquired)
        {
            var scratch = RentGroupScratch();
            var deferredCommits = default(DeferredCommitBuffer);
            DbLeaseSlot? releaseSlot = null; var faulted = false;
            try
            {
                try
                {
                    if (slot.Catalog is { } fastCatalog)
                    {
                        if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { task = ValueTask.FromResult<WriteDocumentOutcome>(new CollectionNotFound(collectionName)); return true; }
                        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
                        if ((hasEpoch || !opLogEnabled) && TryRentLocalRawWriter(slot, databaseKey, out var writer))
                        {
                            using (writer)
                            {
                                releaseSlot = slot;
                                var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                                slot.EnterGroupLeader();
                                try
                                {
                                    var leaderOutcome = InsertAndCommitOrCoalesceRaw(
                                        writer.Handle, writer.State, slot, databaseKey, fastCompiled, payload, explicitId,
                                        epoch, opLogEnabled, scratch, ref deferredCommits, out var retryLeaderSlow, out var fatalRollback, cancellationToken);
                                    if (CompleteLeaderOrRetry(writer.Handle, writer.State, slot, databaseKey, opLogEnabled, retryLeaderSlow, fatalRollback, ref faulted, scratch, ref deferredCommits))
                                    { task = ValueTask.FromResult(leaderOutcome); return true; }
                                }
                                catch { faulted = true; slot.ExitGroupLeader(); throw; }
                            }
                        }
                    }
                }
                finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
            }
            finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, scratch, ref deferredCommits); }
            task = default; return false;
        }

        PendingGroupWrite? pending = null;
        try
        {
            var schemaVersion = slot.SchemaVersion;
            if (!cancellationToken.IsCancellationRequested && CanEnqueueNonUtf8GroupWaiter(databaseKey)
                && slot.State == HotState.Hot && slot.Catalog is { } hotCat
                && hotCat.TryGetCollection(collectionName, out var fastCol)
                && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _))
                && (explicitId is null || Identifiers.IsValidDocumentId(explicitId)) && CheckPayloadText(payload) is null)
            {
                var preparedOutcome = DocumentCodec.PrepareForWrite(fastCol, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider);
                if (preparedOutcome is PreparedDocument prepared && (prepared.TextValidated || CheckTypedText(fastCol.Schema, payload, partial: false, prepared) is null))
                {
                    pending = new PendingGroupWrite(collectionName, explicitId, payload, schemaVersion, fastCol, prepared, cancellationToken);
                    slot.GroupWrites.Enqueue(pending);
                }
            }
        }
        finally { slot.ExitReader(); }

        if (pending is not null)
        {
            TryPromoteOrCancelWaiter(slot, databaseKey, pending);
            task = AwaitGroupOrSlowInsert(pending, databaseKey, collectionName, payload, explicitId, cancellationToken);
            return true;
        }
        task = default; return false;
    }

    private bool TryUpdateDocumentFastOrGroup(
        string databaseKey, string collectionName, string id, JsonElement payload,
        CancellationToken cancellationToken, out ValueTask<WriteDocumentOutcome> task)
    {
        if (CheckPayloadText(payload) is not null) { task = default; return false; }
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { task = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        var gateAcquired = pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate);

        if (gateAcquired)
        {
            var scratch = RentGroupScratch();
            var deferredCommits = default(DeferredCommitBuffer);
            DbLeaseSlot? releaseSlot = null; var faulted = false;
            try
            {
                try
                {
                    if (slot.Catalog is { } fastCatalog)
                    {
                        if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { task = ValueTask.FromResult<WriteDocumentOutcome>(new CollectionNotFound(collectionName)); return true; }
                        if (fastCompiled.Schema.Mode != CollectionMode.Schemaless
                            && (!fastCompiled.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                            && TryCompileFastDirectPatch(fastCompiled, payload, out var fastPatch)
                            && TryRunLeaderUpdate(slot, databaseKey, collectionName, fastCompiled, id, ref fastPatch, formatBookmark: false, ref releaseSlot, scratch, ref deferredCommits, ref faulted, cancellationToken, out var leaderOutcome, out _, out _, out _))
                        { task = ValueTask.FromResult(leaderOutcome); return true; }
                    }
                }
                finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
            }
            finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, scratch, ref deferredCommits); }
            task = default; return false;
        }

        PendingGroupUpdate? pending = null;
        try
        {
            var schemaVersion = slot.SchemaVersion;
            if (!cancellationToken.IsCancellationRequested && CanEnqueueNonUtf8GroupWaiter(databaseKey)
                && slot.State == HotState.Hot && slot.Catalog is { } hotCat
                && hotCat.TryGetCollection(collectionName, out var fastCol) && fastCol.Schema.Mode != CollectionMode.Schemaless
                && (!fastCol.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _))
                && TryCompileFastDirectPatch(fastCol, payload, out var fastPatch))
            {
                pending = new PendingGroupUpdate(collectionName, id, payload, schemaVersion, fastCol, fastPatch, cancellationToken);
                slot.GroupWrites.Enqueue(pending);
            }
        }
        finally { slot.ExitReader(); }

        if (pending is not null)
        {
            TryPromoteOrCancelWaiter(slot, databaseKey, pending);
            task = AwaitGroupOrSlowUpdate(pending, databaseKey, collectionName, id, payload, cancellationToken);
            return true;
        }
        task = default; return false;
    }

    private bool CompleteLeaderOrRetry(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, bool opLogEnabled,
        bool retryLeaderSlow, bool fatalRollback, ref bool faulted, GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits)
    {
        if (retryLeaderSlow)
        {
            slot.ExitGroupLeader(); if (fatalRollback) { faulted = true; }
            return false;
        }
        DrainGroupBatchesRaw(db, state, slot, databaseKey, opLogEnabled, maxBatches: 1, scratch, ref deferredCommits);
        return true;
    }

    private static void ReleaseHotGate(DbLeaseSlot slot, KeyedGatePool.GateEntry? pinnedGate, ref KeyedGatePool.FastGateLease fallbackGate)
    { if (pinnedGate is not null) { KeyedGatePool.ExitPinned(pinnedGate); } else { fallbackGate.Dispose(); } slot.ExitReader(); }

    private void FinishLeaderSession(string databaseKey, DbLeaseSlot? releaseSlot, bool faulted, GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits, bool gateReleased = true)
    {
        try
        {
            FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
            FlushDeferredGroupCompletions(scratch.Deferred);
            if (releaseSlot is not null && !releaseSlot.GroupWrites.IsEmpty)
            {
                if (faulted || !gateReleased) { releaseSlot.CancelPendingGroupWrites(); }
                else { ScheduleBackgroundGroupDrain(databaseKey, releaseSlot); }
            }
        }
        finally { ReturnGroupScratch(scratch); }
    }

    private void ScheduleBackgroundGroupDrain(string databaseKey, DbLeaseSlot slot) =>
        ThreadPool.UnsafeQueueUserWorkItem(
            static state => state.Engine.RunBackgroundGroupDrain(state.DatabaseKey, state.Slot),
            (Engine: this, DatabaseKey: databaseKey, Slot: slot),
            preferLocal: false);

    private void RunBackgroundGroupDrain(string databaseKey, DbLeaseSlot slot)
    {
        if (slot.GroupWrites.IsEmpty) { return; }
        if (TryDrainGroupWrites(databaseKey, slot, maxBatches: 2))
        {
            if (!slot.GroupWrites.IsEmpty) { ScheduleBackgroundGroupDrain(databaseKey, slot); }
            return;
        }
        Thread.MemoryBarrier();
        if (!slot.IsGroupLeaderActive && !slot.GroupWrites.IsEmpty) { slot.CancelPendingGroupWrites(); }
    }

    private void TryPromoteOrCancelWaiter(DbLeaseSlot slot, string databaseKey, PendingGroupWrite pending)
    {
        Thread.MemoryBarrier();
        if (slot.IsGroupLeaderActive) { return; }
        if (TryDrainGroupWrites(databaseKey, slot, maxBatches: 1))
        {
            if (!slot.GroupWrites.IsEmpty) { ScheduleBackgroundGroupDrain(databaseKey, slot); }
            return;
        }
        Thread.MemoryBarrier();
        if (!slot.IsGroupLeaderActive) { pending.CancelToSlowPath(); }
    }

    private bool TryDrainGroupWrites(string databaseKey, DbLeaseSlot targetSlot, int maxBatches)
    {
        var readerSlot = _hot.TryEnterReader(databaseKey);
        if (readerSlot is null) { targetSlot.CancelPendingGroupWrites(); return true; }
        if (!ReferenceEquals(readerSlot, targetSlot)) { readerSlot.ExitReader(); targetSlot.CancelPendingGroupWrites(); return true; }

        var pinnedGate = readerSlot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate))) { readerSlot.ExitReader(); return false; }

        var scratch = RentGroupScratch();
        var deferredCommits = default(DeferredCommitBuffer);
        var faulted = false; var drained = false;
        try
        {
            try
            {
                if (readerSlot.Catalog is not null && TryRentLocalRawWriter(readerSlot, databaseKey, out var writer))
                {
                    using (writer)
                    {
                        drained = true;
                        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                        readerSlot.EnterGroupLeader();
                        try { DrainGroupBatchesRaw(writer.Handle, writer.State, readerSlot, databaseKey, opLogEnabled, maxBatches, scratch, ref deferredCommits); }
                        catch { faulted = true; readerSlot.ExitGroupLeader(); throw; }
                    }
                }
            }
            finally { ReleaseHotGate(readerSlot, pinnedGate, ref fallbackGate); }
        }
        finally
        {
            try
            {
                FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
                FlushDeferredGroupCompletions(scratch.Deferred);
                if (faulted || !drained) { targetSlot.CancelPendingGroupWrites(); }
            }
            finally { ReturnGroupScratch(scratch); }
        }
        return true;
    }

    private WriteClockCell GetSeededWriteClock(string databaseKey, sqlite3 db)
    {
        var clock = _hot.GetWriteClock(databaseKey);
        if (!clock.IsSeeded) { SeedWriteClockFromOpLog(clock, db); }
        return clock;
    }

    private static void CleanupUncommittedRaw(sqlite3 db, RawHandleState? state, PendingGroupWrite? inFlightItem, List<GroupCompletion> batchCommitted, List<GroupCompletion> batchErrors)
    { inFlightItem?.AbortClaimedToSlowPath(); AbortUncommittedBatch(batchCommitted); AbortUncommittedBatch(batchErrors); SqliteRaw.RollbackQuietlyRaw(db, state); }

    private WriteDocumentOutcome InsertAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        JsonElement payload, string? explicitId, CollectionEpoch epoch, bool opLogEnabled,
        GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits, out bool retryLeaderSlow, out bool fatalRollback, CancellationToken cancellationToken)
    {
        retryLeaderSlow = false; fatalRollback = false;
        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId)) { return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage); }
        if (CheckPayloadText(payload) is { } badText) { return badText; }

        var ulidNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider, unixTimeMs: ulidNowMs);
        if (preparedOutcome is DocumentValidationError invalid) { return new EngineValidationFailure(invalid.Message); }

        var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
        if (!prepared.TextValidated && CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul) { return nul; }
        return InsertPreparedAndCommitOrCoalesceRaw(db, state, slot, databaseKey, compiled, prepared, epoch, opLogEnabled, formatBookmark: false, scratch, ref deferredCommits, out retryLeaderSlow, out fatalRollback, out _, out _, out _, cancellationToken);
    }

    private static void WaitForAdaptiveGroupWindow(DbLeaseSlot slot, CancellationToken cancellationToken, bool hasQueuedItem = false)
    {
        if (cancellationToken.IsCancellationRequested || slot.State != HotState.Hot)
        {
            return;
        }

        var queueEmpty = slot.GroupWrites.IsEmpty;
        if (Environment.ProcessorCount <= 1)
        {
            if (queueEmpty && slot.HasRecentGroupPressure(Environment.TickCount64, GroupPressureRecencyMs))
            {
                Thread.Yield();
            }

            return;
        }

        if (!hasQueuedItem && queueEmpty && !slot.HasRecentGroupPressure(Environment.TickCount64, GroupPressureRecencyMs))
        {
            return;
        }

        if (!queueEmpty && slot.GroupWrites.Count >= GroupCoalesceTargetDepth)
        {
            return;
        }

        var deadline = Stopwatch.GetTimestamp() + GroupCoalesceWindowTicks;
        while (!cancellationToken.IsCancellationRequested && slot.State == HotState.Hot)
        {
            if (slot.GroupWrites.Count >= GroupCoalesceTargetDepth || Stopwatch.GetTimestamp() >= deadline)
            {
                return;
            }

            Thread.Yield();
        }
    }

    private WriteDocumentOutcome InsertPreparedAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        PreparedDocument prepared, CollectionEpoch epoch, bool opLogEnabled, bool formatBookmark,
        GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits,
        out bool retryLeaderSlow, out bool fatalRollback, out long leaderSeq, out long leaderHlc, out string? leaderFormattedBookmark,
        CancellationToken cancellationToken)
    {
        retryLeaderSlow = false; fatalRollback = false; leaderSeq = 0; leaderHlc = 0; leaderFormattedBookmark = null;
        WaitForAdaptiveGroupWindow(slot, cancellationToken);
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { return refused; }

        var committed = false; PendingGroupWrite? inFlightItem = null;
        scratch.ResetBatch();
        try
        {
            var batchWallTicks = timeProvider.GetUtcNow().UtcTicks;
            var writeClock = GetSeededWriteClock(databaseKey, db);
            var utcNow = new DateTimeOffset(writeClock.NextUtcTicks(batchWallTicks), TimeSpan.Zero);
            var nowMs = utcNow.ToUnixTimeMilliseconds();
            Span<byte> nowBuf = stackalloc byte[28];
            var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
            var writeOutcome = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, cancellationToken);
            if (writeOutcome is not StoredDocument doc) { return writeOutcome; }

            var opOutcome = BuildPendingWriteOp(OpLogKinds.DocumentInsert, compiled.Schema.Name, doc, snapshotUtf8, dataBytes, nowUtf8);
            if (opOutcome is not PendingOp pendingOp) { return opOutcome switch { EngineValidationFailure tooLarge => tooLarge, PendingOp => new StorageFailure("Unexpected write op state.") }; }

            if (slot.GroupWrites.IsEmpty)
            {
                var commitOutcome = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, epoch, nowMs, nowUtf8, compiled.NameUtf8, ref deferredCommits, out var committedSeq, out var committedHlc, cancellationToken);
                if (commitOutcome is int)
                {
                    committed = true;
                    slot.RecordGroupBatchSize(1);
                    if (committedSeq > 0)
                    {
                        leaderSeq = committedSeq;
                        leaderHlc = committedHlc;
                        if (formatBookmark) { leaderFormattedBookmark = slot.FormatLocalBookmark(nodeId, committedSeq, committedHlc); }
                    }
                    return doc;
                }
                return MapWriteError(commitOutcome);
            }

            return CoalesceAndCommitLeaderBatchRaw(
                db, state, slot, databaseKey, doc, pendingOp, epoch, compiled.NameUtf8, opLogEnabled, formatBookmark, writeClock, batchWallTicks, nowMs, nowUtf8,
                scratch, ref deferredCommits, ref inFlightItem, out committed, out retryLeaderSlow, out fatalRollback, out leaderSeq, out leaderHlc, out leaderFormattedBookmark, cancellationToken);
        }
        finally { if (!committed) { CleanupUncommittedRaw(db, state, inFlightItem, scratch.BatchCommitted, scratch.BatchErrors); scratch.ResetBatch(); } }
    }

    private WriteDocumentOutcome UpdateDirectAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        string id, ref FastTypedPatch fastPatch, CollectionEpoch epoch, bool opLogEnabled, bool formatBookmark,
        GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits,
        out bool retryLeaderSlow, out bool fatalRollback, out long leaderSeq, out long leaderHlc, out string? leaderFormattedBookmark,
        CancellationToken cancellationToken)
    {
        retryLeaderSlow = false; fatalRollback = false; leaderSeq = 0; leaderHlc = 0; leaderFormattedBookmark = null;
        WaitForAdaptiveGroupWindow(slot, cancellationToken);
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { return refused; }

        var committed = false; PendingGroupWrite? inFlightItem = null;
        scratch.ResetBatch();
        try
        {
            var batchWallTicks = timeProvider.GetUtcNow().UtcTicks;
            var writeClock = GetSeededWriteClock(databaseKey, db);
            var utcNow = new DateTimeOffset(writeClock.NextUtcTicks(batchWallTicks), TimeSpan.Zero);
            var nowMs = utcNow.ToUnixTimeMilliseconds();
            Span<byte> nowBuf = stackalloc byte[28];
            var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
            var writeOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, ref fastPatch, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, cancellationToken);
            if (writeOutcome is not StoredDocument doc) { return writeOutcome; }
            writeClock.ObserveUtcTicks(doc.UpdatedAt.UtcTicks);

            var opOutcome = BuildPendingWriteOp(OpLogKinds.DocumentUpdate, compiled.Schema.Name, doc, snapshotUtf8, dataBytes, nowUtf8);
            if (opOutcome is not PendingOp pendingOp) { return opOutcome switch { EngineValidationFailure tooLarge => tooLarge, PendingOp => new StorageFailure("Unexpected write op state.") }; }

            if (slot.GroupWrites.IsEmpty)
            {
                var commitOutcome = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, epoch, nowMs, nowUtf8, compiled.NameUtf8, ref deferredCommits, out var committedSeq, out var committedHlc, cancellationToken);
                if (commitOutcome is int)
                {
                    committed = true;
                    slot.RecordGroupBatchSize(1);
                    if (committedSeq > 0)
                    {
                        leaderSeq = committedSeq;
                        leaderHlc = committedHlc;
                        if (formatBookmark) { leaderFormattedBookmark = slot.FormatLocalBookmark(nodeId, committedSeq, committedHlc); }
                    }
                    return doc;
                }
                return MapWriteError(commitOutcome);
            }

            return CoalesceAndCommitLeaderBatchRaw(
                db, state, slot, databaseKey, doc, pendingOp, epoch, compiled.NameUtf8, opLogEnabled, formatBookmark, writeClock, batchWallTicks, nowMs, nowUtf8,
                scratch, ref deferredCommits, ref inFlightItem, out committed, out retryLeaderSlow, out fatalRollback, out leaderSeq, out leaderHlc, out leaderFormattedBookmark, cancellationToken);
        }
        finally { if (!committed) { CleanupUncommittedRaw(db, state, inFlightItem, scratch.BatchCommitted, scratch.BatchErrors); scratch.ResetBatch(); } }
    }

    private WriteDocumentOutcome CoalesceAndCommitLeaderBatchRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        StoredDocument leaderDoc, PendingOp leaderOp, CollectionEpoch leaderEpoch, byte[] leaderCollectionUtf8,
        bool opLogEnabled, bool formatBookmark, WriteClockCell writeClock, long batchWallTicks, long nowMs, ReadOnlySpan<byte> nowUtf8,
        GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits,
        ref PendingGroupWrite? inFlightItem, out bool committed, out bool retryLeaderSlow, out bool fatalRollback,
        out long leaderSeq, out long leaderHlc, out string? leaderFormattedBookmark,
        CancellationToken cancellationToken)
    {
        committed = false; retryLeaderSlow = false; fatalRollback = false; leaderSeq = 0; leaderHlc = 0; leaderFormattedBookmark = null;
        var pendingOps = scratch.PendingOps; var opEpochs = scratch.OpEpochs;
        var batchCommitted = scratch.BatchCommitted; var batchErrors = scratch.BatchErrors;
        var sameEpoch = true; var sameCollection = true; byte[]? singleCollectionUtf8 = null;
        AddBatchOp(pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, leaderOp, leaderEpoch, leaderCollectionUtf8);

        Span<byte> itemNowBuf = stackalloc byte[28];
        nowUtf8.CopyTo(itemNowBuf);
        var lastNowLen = nowUtf8.Length;
        var lastNowMs = nowMs;
        var drained = 0; var status = DrainedWriteStatus.Ok;
        while (status == DrainedWriteStatus.Ok && drained < MaxGroupCommitBatch - 1 && slot.GroupWrites.TryDequeue(out var next))
        {
            if (!next.TryClaimForExecution()) { continue; }
            if (next.CancellationToken.IsCancellationRequested) { next.CompleteCanceled(); continue; }
            inFlightItem = next;
            var itemUtcNow = new DateTimeOffset(writeClock.NextUtcTicks(batchWallTicks), TimeSpan.Zero);
            lastNowMs = itemUtcNow.ToUnixTimeMilliseconds();
            lastNowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(itemUtcNow, itemNowBuf);
            status = ExecuteDrainedGroupWrite(db, state, slot, databaseKey, next, opLogEnabled, writeClock, itemUtcNow, itemNowBuf[..lastNowLen], pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, batchErrors, scratch.Deferred);
            inFlightItem = null; drained++;
        }

        if (status != DrainedWriteStatus.Ok) { retryLeaderSlow = true; fatalRollback = status == DrainedWriteStatus.FatalStorage; return default; }

        var commitOutcome = CommitGroupOpsRaw(db, state, slot, databaseKey, pendingOps, opEpochs, sameEpoch, sameCollection, singleCollectionUtf8, lastNowMs, itemNowBuf[..lastNowLen], ref deferredCommits, out var committedSeq, out var committedHlc, cancellationToken);
        if (commitOutcome is int)
        {
            committed = true;
            slot.RecordGroupBatchSize(pendingOps.Count);
            if (committedSeq > 0)
            {
                var formattedBookmark = formatBookmark || AnyWantsBookmark(batchCommitted) ? slot.FormatLocalBookmark(nodeId, committedSeq, committedHlc) : null;
                leaderSeq = committedSeq;
                leaderHlc = committedHlc;
                leaderFormattedBookmark = formattedBookmark;
                StampBatchBookmarks(batchCommitted, nodeId, committedSeq, committedHlc, formattedBookmark);
            }
            scratch.Deferred.AddRange(batchCommitted); batchCommitted.Clear();
            if (batchErrors.Count > 0) { scratch.Deferred.AddRange(batchErrors); batchErrors.Clear(); }
            return leaderDoc;
        }

        var commitErr = MapWriteError(commitOutcome);
        AppendBatchErrorCompletions(scratch.Deferred, batchCommitted, commitErr); batchCommitted.Clear();
        if (batchErrors.Count > 0) { AbortUncommittedBatch(batchErrors); batchErrors.Clear(); }
        return commitErr;
    }

    private void DrainGroupBatchesRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        bool opLogEnabled, int maxBatches, GroupBatchScratch scratch, ref DeferredCommitBuffer deferredCommits)
    {
        var leaderExited = false;
        Span<byte> nowBuf = stackalloc byte[28];
        for (var batchIndex = 0; batchIndex < maxBatches; batchIndex++)
        {
            if (slot.GroupWrites.IsEmpty) { break; }
            if (slot.State != HotState.Hot || slot.Catalog is null)
            { slot.ExitGroupLeader(); leaderExited = true; slot.CancelPendingGroupWrites(); return; }

            WaitForAdaptiveGroupWindow(slot, CancellationToken.None, hasQueuedItem: true);
            if (slot.State != HotState.Hot || slot.Catalog is null)
            { slot.ExitGroupLeader(); leaderExited = true; slot.CancelPendingGroupWrites(); return; }

            PendingGroupWrite? firstClaimed = null;
            while (slot.GroupWrites.TryDequeue(out var candidate))
            {
                if (!candidate.TryClaimForExecution()) { continue; }
                if (candidate.CancellationToken.IsCancellationRequested) { candidate.CompleteCanceled(); continue; }
                firstClaimed = candidate; break;
            }
            if (firstClaimed is null) { break; }
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out _))
            { slot.ExitGroupLeader(); leaderExited = true; firstClaimed.AbortClaimedToSlowPath(); slot.CancelPendingGroupWrites(); return; }

            scratch.ResetBatch();
            var pendingOps = scratch.PendingOps; var opEpochs = scratch.OpEpochs;
            var batchCommitted = scratch.BatchCommitted; var batchErrors = scratch.BatchErrors;
            var sameEpoch = true; var sameCollection = true; byte[]? singleCollectionUtf8 = null;
            var committed = false; var status = DrainedWriteStatus.Ok; PendingGroupWrite? inFlightItem = firstClaimed;
            try
            {
                var batchWallTicks = timeProvider.GetUtcNow().UtcTicks;
                var writeClock = GetSeededWriteClock(databaseKey, db);
                var utcNow = new DateTimeOffset(writeClock.NextUtcTicks(batchWallTicks), TimeSpan.Zero);
                var nowMs = utcNow.ToUnixTimeMilliseconds();
                var nowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf);
                status = ExecuteDrainedGroupWrite(db, state, slot, databaseKey, firstClaimed, opLogEnabled, writeClock, utcNow, nowBuf[..nowLen], pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, batchErrors, scratch.Deferred);
                inFlightItem = null;

                var count = 1;
                while (status == DrainedWriteStatus.Ok && count < MaxGroupCommitBatch && slot.GroupWrites.TryDequeue(out var next))
                {
                    if (!next.TryClaimForExecution()) { continue; }
                    if (next.CancellationToken.IsCancellationRequested) { next.CompleteCanceled(); continue; }
                    inFlightItem = next;
                    utcNow = new DateTimeOffset(writeClock.NextUtcTicks(batchWallTicks), TimeSpan.Zero);
                    nowMs = utcNow.ToUnixTimeMilliseconds();
                    nowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf);
                    status = ExecuteDrainedGroupWrite(db, state, slot, databaseKey, next, opLogEnabled, writeClock, utcNow, nowBuf[..nowLen], pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, batchErrors, scratch.Deferred);
                    inFlightItem = null; count++;
                }

                if (status == DrainedWriteStatus.Ok)
                {
                    if (pendingOps.Count == 0)
                    {
                        SqliteRaw.RollbackQuietlyRaw(db, state); committed = true;
                        if (batchErrors.Count > 0) { scratch.Deferred.AddRange(batchErrors); batchErrors.Clear(); }
                    }
                    else
                    {
                        var commitOutcome = CommitGroupOpsRaw(db, state, slot, databaseKey, pendingOps, opEpochs, sameEpoch, sameCollection, singleCollectionUtf8, nowMs, nowBuf[..nowLen], ref deferredCommits, out var committedSeq, out var committedHlc, CancellationToken.None);
                        if (commitOutcome is int)
                        {
                            committed = true;
                            slot.RecordGroupBatchSize(pendingOps.Count);
                            if (committedSeq > 0)
                            {
                                var formattedBookmark = AnyWantsBookmark(batchCommitted) ? slot.FormatLocalBookmark(nodeId, committedSeq, committedHlc) : null;
                                StampBatchBookmarks(batchCommitted, nodeId, committedSeq, committedHlc, formattedBookmark);
                            }
                            scratch.Deferred.AddRange(batchCommitted); batchCommitted.Clear();
                            if (batchErrors.Count > 0) { scratch.Deferred.AddRange(batchErrors); batchErrors.Clear(); }
                        }
                        else
                        {
                            var commitErr = MapWriteError(commitOutcome);
                            AppendBatchErrorCompletions(scratch.Deferred, batchCommitted, commitErr); batchCommitted.Clear();
                            if (batchErrors.Count > 0) { AbortUncommittedBatch(batchErrors); batchErrors.Clear(); }
                        }
                    }
                }
            }
            finally { if (!committed) { CleanupUncommittedRaw(db, state, inFlightItem, batchCommitted, batchErrors); scratch.ResetBatch(); } }

            if (status == DrainedWriteStatus.FatalStorage)
            { slot.ExitGroupLeader(); leaderExited = true; slot.CancelPendingGroupWrites(); return; }
        }
        if (!leaderExited) { slot.ExitGroupLeader(); }
    }

    private SqliteWriteOutcome CommitGroupOpsRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs, bool sameEpoch, bool sameCollection,
        byte[]? singleCollectionUtf8, long nowMs, ReadOnlySpan<byte> nowUtf8,
        ref DeferredCommitBuffer deferredCommits, out long committedSeq, out long committedHlc, CancellationToken cancellationToken)
    {
        if (pendingOps.Count == 1)
        {
            var singleOp = pendingOps[0];
            return CommitSingleWriteRaw(db, state, slot, databaseKey, in singleOp, opEpochs[0], nowMs, nowUtf8, singleCollectionUtf8, ref deferredCommits, out committedSeq, out committedHlc, cancellationToken);
        }
        return CommitBatchWriteRaw(db, state, slot, databaseKey, pendingOps, sameEpoch ? opEpochs[0] : CollectionEpoch.None, sameEpoch ? null : opEpochs, nowMs, nowUtf8, sameCollection ? singleCollectionUtf8 : default, ref deferredCommits, out committedSeq, out committedHlc, cancellationToken);
    }

    private DrainedWriteStatus ExecuteDrainedGroupWrite(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, PendingGroupWrite item,
        bool opLogEnabled, WriteClockCell writeClock, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8,
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs,
        ref bool sameEpoch, ref bool sameCollection, ref byte[]? singleCollectionUtf8,
        List<GroupCompletion> batchCommitted, List<GroupCompletion> batchErrors, List<GroupCompletion> deferred)
    {
        if (item.CancellationToken.IsCancellationRequested) { item.CompleteCanceled(); return DrainedWriteStatus.Ok; }
        if (slot.State != HotState.Hot || slot.Catalog is null || slot.SchemaVersion != item.SchemaVersion || item.Compiled is not { } compiled)
        { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }

        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, compiled.Schema.Name, out var cachedEpoch);
        if (!hasEpoch && opLogEnabled) { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }
        var itemEpoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;

        if (!item.IsUpdate)
        {
            if (!item.HasPrepared) { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }
            var estimatedBytes = compiled.Schema.Mode == CollectionMode.Schemaless ? item.Prepared.FullDataJson.Length : item.Prepared.GetSourceUtf8Span().Length;
            if (estimatedBytes >= (_maxDocumentBytes >> 1))
            {
                _ = DocumentCodec.BuildSnapshotAndRawJsonForPrepared(compiled, item.Prepared, nowUtf8, out var preSnap, out var preBytes);
                if (preBytes > _maxDocumentBytes)
                {
                    var nowText = Encoding.UTF8.GetString(nowUtf8);
                    var actualBytes = EngineJson.DocumentValueBytesUtf8(item.Prepared.Id, nowText, nowText, new DocumentSnapshotUtf8(preSnap, preBytes));
                    if (actualBytes > _maxDocumentBytes) { batchErrors.Add(new GroupCompletion(item, new EngineValidationFailure($"Document is {actualBytes} bytes; the maximum is {_maxDocumentBytes} bytes."))); return DrainedWriteStatus.Ok; }
                }
            }
            var writeOutcome = ExecuteInsertPreparedRaw(db, state, compiled, item.Prepared, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, CancellationToken.None);
            return RecordDrainedOutcome(compiled, item, OpLogKinds.DocumentInsert, writeOutcome, snapshotUtf8, dataBytes, nowUtf8, itemEpoch, pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, batchErrors, deferred);
        }

        if (item is not PendingGroupUpdate updateItem || updateItem.Id is not { } docId || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1))
        { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }

        var updateOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, docId, ref updateItem.Patch, utcNow, nowUtf8, out var updSnapshotUtf8, out var updDataBytes, CancellationToken.None);
        if (updateOutcome is StoredDocument updatedDoc) { writeClock.ObserveUtcTicks(updatedDoc.UpdatedAt.UtcTicks); }
        return RecordDrainedOutcome(compiled, item, OpLogKinds.DocumentUpdate, updateOutcome, updSnapshotUtf8, updDataBytes, nowUtf8, itemEpoch, pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, batchErrors, deferred);
    }

    private DrainedWriteStatus RecordDrainedOutcome(
        CompiledCollection compiled, PendingGroupWrite item, string opKind,
        WriteDocumentOutcome writeOutcome, byte[]? snapshotUtf8, int dataBytes, ReadOnlySpan<byte> nowUtf8, CollectionEpoch itemEpoch,
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs,
        ref bool sameEpoch, ref bool sameCollection, ref byte[]? singleCollectionUtf8,
        List<GroupCompletion> batchCommitted, List<GroupCompletion> batchErrors, List<GroupCompletion> deferred)
    {
        if (writeOutcome is StoredDocument doc)
        {
            var opOutcome = BuildPendingWriteOp(opKind, compiled.Schema.Name, doc, snapshotUtf8, dataBytes, nowUtf8);
            if (opOutcome is PendingOp pendingOp)
            {
                AddBatchOp(pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, pendingOp, itemEpoch, compiled.NameUtf8);
                batchCommitted.Add(new GroupCompletion(item, doc)); return DrainedWriteStatus.Ok;
            }
            WriteDocumentOutcome opError = opOutcome switch { EngineValidationFailure tooLarge => tooLarge, PendingOp => new StorageFailure("Unexpected write op state.") };
            deferred.Add(new GroupCompletion(item, opError)); return DrainedWriteStatus.RollbackBatch;
        }
        if (writeOutcome is StorageFailure) { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.FatalStorage; }
        batchErrors.Add(new GroupCompletion(item, writeOutcome)); return DrainedWriteStatus.Ok;
    }

    private DocumentOpOutcome BuildPendingWriteOp(string opKind, string collectionName, StoredDocument doc, byte[]? snapshotUtf8, int dataBytes, ReadOnlySpan<byte> nowUtf8)
    {
        if (snapshotUtf8 is not null)
        {
            if (dataBytes > _maxDocumentBytes)
            {
                var actualBytes = EngineJson.DocumentValueBytesUtf8(doc.Id, QueryCompiler.FormatTimestamp(doc.CreatedAt), Encoding.UTF8.GetString(nowUtf8), new DocumentSnapshotUtf8(snapshotUtf8, dataBytes));
                if (actualBytes > _maxDocumentBytes) { return new EngineValidationFailure($"Document is {actualBytes} bytes; the maximum is {_maxDocumentBytes} bytes."); }
            }
            return DocumentWriteOpFromSnapshot(opKind, collectionName, doc.Id, snapshotUtf8);
        }
        return DocumentWriteOp(opKind, collectionName, doc);
    }

    private static void AddBatchOp(
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs,
        ref bool sameEpoch, ref bool sameCollection, ref byte[]? singleCollectionUtf8,
        PendingOp pendingOp, CollectionEpoch itemEpoch, byte[] collectionUtf8)
    {
        if (opEpochs.Count == 0) { singleCollectionUtf8 = collectionUtf8; }
        else
        {
            if (opEpochs[0] != itemEpoch) { sameEpoch = false; }
            if (sameCollection && !ReferenceEquals(singleCollectionUtf8, collectionUtf8) && !string.Equals(pendingOps[0].Collection, pendingOp.Collection, StringComparison.Ordinal))
            { sameCollection = false; singleCollectionUtf8 = null; }
        }
        pendingOps.Add(pendingOp); opEpochs.Add(itemEpoch);
    }

    private static bool AnyWantsBookmark(List<GroupCompletion> batchCommitted)
    { for (var i = 0; i < batchCommitted.Count; i++) { if (batchCommitted[i].Item.FormatBookmark) { return true; } } return false; }

    private static void StampBatchBookmarks(List<GroupCompletion> batchCommitted, string originNode, long seq, long hlc, string? formattedBookmark)
    { for (var i = 0; i < batchCommitted.Count; i++) { batchCommitted[i].Item.StampBookmark(originNode, seq, hlc, formattedBookmark); } }

    private static void AppendBatchErrorCompletions(List<GroupCompletion> deferred, List<GroupCompletion> batchCommitted, WriteDocumentOutcome errorOutcome)
    { for (var i = 0; i < batchCommitted.Count; i++) { deferred.Add(new GroupCompletion(batchCommitted[i].Item, errorOutcome)); } }

    private static void AbortUncommittedBatch(List<GroupCompletion> batchCommitted)
    { for (var i = 0; i < batchCommitted.Count; i++) { batchCommitted[i].Item.AbortClaimedToSlowPath(); } }

    private static void FlushDeferredGroupCompletions(List<GroupCompletion> deferred)
    { for (var i = 0; i < deferred.Count; i++) { deferred[i].Item.Complete(deferred[i].Outcome); } }
}
