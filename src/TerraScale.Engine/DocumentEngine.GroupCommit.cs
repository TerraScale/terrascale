using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal class PendingGroupWrite
{
    private int _state;
    public readonly bool IsUpdate;
    public readonly string CollectionName;
    public readonly string? Id;
    public readonly JsonElement Payload;
    public readonly int SchemaVersion;
    public readonly CompiledCollection? Compiled;
    public readonly PreparedDocument Prepared;
    public readonly bool HasPrepared;
    public readonly TaskCompletionSource<WriteDocumentOutcome?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PendingGroupWrite(string collectionName, string? id, JsonElement payload, int schemaVersion, CompiledCollection compiled, PreparedDocument prepared)
    { IsUpdate = false; CollectionName = collectionName; Id = id; Payload = payload; SchemaVersion = schemaVersion; Compiled = compiled; Prepared = prepared; HasPrepared = true; }

    protected PendingGroupWrite(string collectionName, string id, JsonElement payload, int schemaVersion, CompiledCollection compiled)
    { IsUpdate = true; CollectionName = collectionName; Id = id; Payload = payload; SchemaVersion = schemaVersion; Compiled = compiled; }

    public bool TryClaimForExecution() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
    public void CancelToSlowPath() { if (Interlocked.CompareExchange(ref _state, 2, 0) == 0) { Completion.TrySetResult(null); } }
    public void AbortClaimedToSlowPath() => Completion.TrySetResult(null);
    public void Complete(WriteDocumentOutcome outcome) => Completion.TrySetResult(outcome);
}

public sealed partial class DocumentEngine
{
    private sealed class PendingGroupUpdate(
        string collectionName, string id, JsonElement payload, int schemaVersion, CompiledCollection compiled, FastTypedPatch patch)
        : PendingGroupWrite(collectionName, id, payload, schemaVersion, compiled)
    {
        public FastTypedPatch Patch = patch;
    }

    private readonly record struct GroupCompletion(PendingGroupWrite Item, WriteDocumentOutcome Outcome);

    private enum DrainedWriteStatus : byte { Ok, RollbackBatch, FatalStorage }

    private const int MaxGroupCommitBatch = 32;

    public ValueTask<WriteDocumentOutcome> InsertDocumentUtf8Async(
        string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentOutcome>(cancellationToken); }
        return TryInsertDocumentUtf8Fast(databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken, out var fastTask)
            ? fastTask : InsertDocumentUtf8FallbackAsync(databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken);
    }

    public ValueTask<WriteDocumentOutcome> UpdateDocumentUtf8Async(
        string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8, bool partial = true, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure("Invalid document id.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentOutcome>(cancellationToken); }
        return partial && TryUpdateDocumentUtf8Fast(databaseKey, collectionName, id, payloadUtf8, cancellationToken, out var fastTask)
            ? fastTask : UpdateDocumentUtf8FallbackAsync(databaseKey, collectionName, id, payloadUtf8, partial, cancellationToken);
    }

    private async ValueTask<WriteDocumentOutcome> InsertDocumentUtf8FallbackAsync(
        string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadUtf8); }
        catch (JsonException ex) { return new EngineValidationFailure($"Invalid JSON payload: {ex.Message}"); }
        using (doc) { return await InsertDocumentAsync(databaseKey, collectionName, doc.RootElement, explicitId, cancellationToken).ConfigureAwait(false); }
    }

    private async ValueTask<WriteDocumentOutcome> UpdateDocumentUtf8FallbackAsync(
        string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8, bool partial, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadUtf8); }
        catch (JsonException ex) { return new EngineValidationFailure($"Invalid JSON payload: {ex.Message}"); }
        using (doc) { return await UpdateDocumentAsync(databaseKey, collectionName, id, doc.RootElement, partial, cancellationToken).ConfigureAwait(false); }
    }

    private bool TryInsertDocumentUtf8Fast(
        string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId,
        CancellationToken cancellationToken, out ValueTask<WriteDocumentOutcome> task)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { task = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        {
            slot.ExitReader(); task = default; return false;
        }

        DbLeaseSlot? releaseSlot = null; List<GroupCompletion>? deferred = null; var faulted = false;
        try
        {
            try
            {
                if (slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { task = ValueTask.FromResult<WriteDocumentOutcome>(new CollectionNotFound(collectionName)); return true; }
                    if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId)) { task = ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$.")); return true; }
                    var ulidNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                    try
                    {
                        if (DocumentCodec.TryPrepareTypedInsertUtf8(fastCompiled, explicitId, payloadUtf8, timeProvider, out var preparedOutcome, unixTimeMs: ulidNowMs, reuseScratch: true))
                        {
                            if (preparedOutcome is DocumentValidationError invalid) { task = ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure(invalid.Message)); return true; }
                            var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
                            var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                            var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
                            if ((hasEpoch || !opLogEnabled) && TryRentDedicatedRawWriter(slot, out var writer))
                            {
                                using (writer)
                                {
                                    releaseSlot = slot;
                                    var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                                    slot.EnterGroupLeader();
                                    try
                                    {
                                        var leaderOutcome = InsertPreparedAndCommitOrCoalesceRaw(
                                            writer.Handle, writer.State, slot, databaseKey, fastCompiled, prepared,
                                            epoch, opLogEnabled, ref deferred, out var retryLeaderSlow, out var fatalRollback, cancellationToken);
                                        if (CompleteLeaderOrRetry(writer.Handle, writer.State, slot, databaseKey, opLogEnabled, retryLeaderSlow, fatalRollback, ref faulted, ref deferred))
                                        { task = ValueTask.FromResult(leaderOutcome); return true; }
                                    }
                                    catch { faulted = true; slot.ExitGroupLeader(); throw; }
                                }
                            }
                        }
                    }
                    finally { DocumentCodec.ClearSingleInsertScratch(fastCompiled.Schema.Fields.Count); }
                }
            }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, deferred); }

        task = default; return false;
    }

    private bool TryUpdateDocumentUtf8Fast(
        string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8,
        CancellationToken cancellationToken, out ValueTask<WriteDocumentOutcome> task)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { task = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        {
            slot.ExitReader(); task = default; return false;
        }

        DbLeaseSlot? releaseSlot = null; List<GroupCompletion>? deferred = null; var faulted = false;
        try
        {
            try
            {
                if (slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { task = ValueTask.FromResult<WriteDocumentOutcome>(new CollectionNotFound(collectionName)); return true; }
                    if (fastCompiled.Schema.Mode != CollectionMode.Schemaless
                        && (!fastCompiled.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                        && TryCompileFastDirectPatchUtf8(fastCompiled, payloadUtf8, out var fastPatch)
                        && TryRunLeaderUpdate(slot, databaseKey, collectionName, fastCompiled, id, ref fastPatch, ref releaseSlot, ref deferred, ref faulted, cancellationToken, out var leaderOutcome))
                    { task = ValueTask.FromResult(leaderOutcome); return true; }
                }
            }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, deferred); }

        task = default; return false;
    }

    private bool TryRunLeaderUpdate(
        DbLeaseSlot slot, string databaseKey, string collectionName, CompiledCollection fastCompiled, string id, ref FastTypedPatch fastPatch,
        ref DbLeaseSlot? releaseSlot, ref List<GroupCompletion>? deferred, ref bool faulted, CancellationToken cancellationToken, out WriteDocumentOutcome leaderOutcome)
    {
        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
        if ((hasEpoch || !opLogEnabled) && TryRentDedicatedRawWriter(slot, out var writer))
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
                        epoch, opLogEnabled, ref deferred, out var retryLeaderSlow, out var fatalRollback, cancellationToken);
                    if (CompleteLeaderOrRetry(writer.Handle, writer.State, slot, databaseKey, opLogEnabled, retryLeaderSlow, fatalRollback, ref faulted, ref deferred)) { return true; }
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
            DbLeaseSlot? releaseSlot = null; List<GroupCompletion>? deferred = null; var faulted = false;
            try
            {
                try
                {
                    if (slot.Catalog is { } fastCatalog)
                    {
                        if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { task = ValueTask.FromResult<WriteDocumentOutcome>(new CollectionNotFound(collectionName)); return true; }
                        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
                        if ((hasEpoch || !opLogEnabled) && TryRentDedicatedRawWriter(slot, out var writer))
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
                                        epoch, opLogEnabled, ref deferred, out var retryLeaderSlow, out var fatalRollback, cancellationToken);
                                    if (CompleteLeaderOrRetry(writer.Handle, writer.State, slot, databaseKey, opLogEnabled, retryLeaderSlow, fatalRollback, ref faulted, ref deferred))
                                    { task = ValueTask.FromResult(leaderOutcome); return true; }
                                }
                                catch { faulted = true; slot.ExitGroupLeader(); throw; }
                            }
                        }
                    }
                }
                finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
            }
            finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, deferred); }
            task = default; return false;
        }

        PendingGroupWrite? pending = null;
        try
        {
            var schemaVersion = slot.SchemaVersion;
            if (!cancellationToken.CanBeCanceled && !cancellationToken.IsCancellationRequested
                && slot.State == HotState.Hot && slot.Catalog is { } hotCat
                && hotCat.TryGetCollection(collectionName, out var fastCol) && fastCol.Schema.Mode != CollectionMode.Schemaless
                && (!fastCol.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _))
                && (explicitId is null || Identifiers.IsValidDocumentId(explicitId)) && CheckPayloadText(payload) is null)
            {
                var preparedOutcome = DocumentCodec.PrepareForWrite(fastCol, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider);
                if (preparedOutcome is PreparedDocument prepared && (prepared.TextValidated || CheckTypedText(fastCol.Schema, payload, partial: false, prepared) is null))
                {
                    pending = new PendingGroupWrite(collectionName, explicitId, payload, schemaVersion, fastCol, prepared);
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
            DbLeaseSlot? releaseSlot = null; List<GroupCompletion>? deferred = null; var faulted = false;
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
                            && TryRunLeaderUpdate(slot, databaseKey, collectionName, fastCompiled, id, ref fastPatch, ref releaseSlot, ref deferred, ref faulted, cancellationToken, out var leaderOutcome))
                        { task = ValueTask.FromResult(leaderOutcome); return true; }
                    }
                }
                finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
            }
            finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, deferred); }
            task = default; return false;
        }

        PendingGroupUpdate? pending = null;
        try
        {
            var schemaVersion = slot.SchemaVersion;
            if (!cancellationToken.CanBeCanceled && !cancellationToken.IsCancellationRequested
                && slot.State == HotState.Hot && slot.Catalog is { } hotCat
                && hotCat.TryGetCollection(collectionName, out var fastCol) && fastCol.Schema.Mode != CollectionMode.Schemaless
                && (!fastCol.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _))
                && TryCompileFastDirectPatch(fastCol, payload, out var fastPatch))
            {
                pending = new PendingGroupUpdate(collectionName, id, payload, schemaVersion, fastCol, fastPatch);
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
        bool retryLeaderSlow, bool fatalRollback, ref bool faulted, ref List<GroupCompletion>? deferred)
    {
        if (retryLeaderSlow)
        {
            slot.ExitGroupLeader(); if (fatalRollback) { faulted = true; }
            FlushDeferredGroupCompletions(deferred); deferred?.Clear(); return false;
        }
        FlushDeferredGroupCompletions(deferred); deferred?.Clear();
        DrainGroupBatchesRaw(db, state, slot, databaseKey, opLogEnabled, exitLeaderAfterFirstBatch: true, ref deferred);
        return true;
    }

    private static void ReleaseHotGate(DbLeaseSlot slot, KeyedGatePool.GateEntry? pinnedGate, ref KeyedGatePool.FastGateLease fallbackGate)
    { if (pinnedGate is not null) { KeyedGatePool.ExitPinned(pinnedGate); } else { fallbackGate.Dispose(); } slot.ExitReader(); }

    private void FinishLeaderSession(string databaseKey, DbLeaseSlot? releaseSlot, bool faulted, List<GroupCompletion>? deferred)
    {
        try
        {
            if (releaseSlot is not null && !releaseSlot.GroupWrites.IsEmpty)
            { if (faulted) { releaseSlot.CancelPendingGroupWrites(); } else { DrainOrphanedGroupWrites(databaseKey, releaseSlot); } }
        }
        finally { FlushDeferredGroupCompletions(deferred); }
    }

    private void TryPromoteOrCancelWaiter(DbLeaseSlot slot, string databaseKey, PendingGroupWrite pending)
    {
        Thread.MemoryBarrier();
        if (slot.IsGroupLeaderActive) { return; }
        if (TryDrainGroupWrites(databaseKey, slot)) { if (!slot.GroupWrites.IsEmpty) { DrainOrphanedGroupWrites(databaseKey, slot); } return; }
        Thread.MemoryBarrier();
        if (!slot.IsGroupLeaderActive) { pending.CancelToSlowPath(); }
    }

    private void DrainOrphanedGroupWrites(string databaseKey, DbLeaseSlot slot)
    {
        for (var attempt = 0; attempt < 2 && !slot.GroupWrites.IsEmpty; attempt++)
        {
            if (TryDrainGroupWrites(databaseKey, slot)) { continue; }
            if (!slot.IsGroupLeaderActive) { slot.CancelPendingGroupWrites(); }
            return;
        }
        if (!slot.GroupWrites.IsEmpty && !slot.IsGroupLeaderActive) { slot.CancelPendingGroupWrites(); }
    }

    private bool TryDrainGroupWrites(string databaseKey, DbLeaseSlot targetSlot)
    {
        var readerSlot = _hot.TryEnterReader(databaseKey);
        if (readerSlot is null) { targetSlot.CancelPendingGroupWrites(); return true; }
        if (!ReferenceEquals(readerSlot, targetSlot)) { readerSlot.ExitReader(); targetSlot.CancelPendingGroupWrites(); return true; }

        var pinnedGate = readerSlot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate))) { readerSlot.ExitReader(); return false; }

        List<GroupCompletion>? deferred = null; var faulted = false; var drained = false;
        try
        {
            try
            {
                if (readerSlot.Catalog is not null && TryRentDedicatedRawWriter(readerSlot, out var writer))
                {
                    using (writer)
                    {
                        drained = true;
                        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
                        readerSlot.EnterGroupLeader();
                        try { DrainGroupBatchesRaw(writer.Handle, writer.State, readerSlot, databaseKey, opLogEnabled, exitLeaderAfterFirstBatch: true, ref deferred); }
                        catch { faulted = true; readerSlot.ExitGroupLeader(); throw; }
                    }
                }
            }
            finally { ReleaseHotGate(readerSlot, pinnedGate, ref fallbackGate); }
        }
        finally
        {
            try { if (faulted || !drained) { targetSlot.CancelPendingGroupWrites(); } }
            finally { FlushDeferredGroupCompletions(deferred); }
        }
        return true;
    }

    private static void CleanupUncommittedRaw(sqlite3 db, RawHandleState? state, PendingGroupWrite? inFlightItem, List<GroupCompletion>? batchCommitted, List<GroupCompletion>? batchErrors)
    { inFlightItem?.AbortClaimedToSlowPath(); AbortUncommittedBatch(batchCommitted); AbortUncommittedBatch(batchErrors); SqliteRaw.RollbackQuietlyRaw(db, state); }

    private WriteDocumentOutcome InsertAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        JsonElement payload, string? explicitId, CollectionEpoch epoch, bool opLogEnabled,
        ref List<GroupCompletion>? deferred, out bool retryLeaderSlow, out bool fatalRollback, CancellationToken cancellationToken)
    {
        retryLeaderSlow = false; fatalRollback = false;
        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId)) { return new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$."); }
        if (CheckPayloadText(payload) is { } badText) { return badText; }

        var ulidNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider, unixTimeMs: ulidNowMs);
        if (preparedOutcome is DocumentValidationError invalid) { return new EngineValidationFailure(invalid.Message); }

        var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
        if (!prepared.TextValidated && CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul) { return nul; }
        return InsertPreparedAndCommitOrCoalesceRaw(db, state, slot, databaseKey, compiled, prepared, epoch, opLogEnabled, ref deferred, out retryLeaderSlow, out fatalRollback, cancellationToken);
    }

    private WriteDocumentOutcome InsertPreparedAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        PreparedDocument prepared, CollectionEpoch epoch, bool opLogEnabled,
        ref List<GroupCompletion>? deferred, out bool retryLeaderSlow, out bool fatalRollback, CancellationToken cancellationToken)
    {
        retryLeaderSlow = false; fatalRollback = false;
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { return refused; }

        var committed = false;
        List<GroupCompletion>? batchCommitted = null; List<GroupCompletion>? batchErrors = null; PendingGroupWrite? inFlightItem = null;
        try
        {
            var utcNow = NextWriteTimestamp(databaseKey, db); var nowMs = utcNow.ToUnixTimeMilliseconds();
            Span<byte> nowBuf = stackalloc byte[28];
            var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
            var writeOutcome = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, cancellationToken);
            if (writeOutcome is not StoredDocument doc) { return writeOutcome; }

            var opOutcome = BuildPendingWriteOp(OpLogKinds.DocumentInsert, compiled.Schema.Name, doc, snapshotUtf8, dataBytes, nowUtf8);
            if (opOutcome is not PendingOp pendingOp) { return opOutcome switch { EngineValidationFailure tooLarge => tooLarge, PendingOp => new StorageFailure("Unexpected write op state.") }; }

            if (slot.GroupWrites.IsEmpty)
            {
                var commitOutcome = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, epoch, nowMs, nowUtf8, compiled.NameUtf8, cancellationToken);
                if (commitOutcome is int) { committed = true; return doc; }
                return MapWriteError(commitOutcome);
            }

            return CoalesceAndCommitLeaderBatchRaw(
                db, state, slot, databaseKey, doc, pendingOp, epoch, compiled.NameUtf8, opLogEnabled, nowMs, nowUtf8,
                ref deferred, out batchCommitted, out batchErrors, ref inFlightItem, out committed, out retryLeaderSlow, out fatalRollback, cancellationToken);
        }
        finally { if (!committed) { CleanupUncommittedRaw(db, state, inFlightItem, batchCommitted, batchErrors); } }
    }

    private WriteDocumentOutcome UpdateDirectAndCommitOrCoalesceRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, CompiledCollection compiled,
        string id, ref FastTypedPatch fastPatch, CollectionEpoch epoch, bool opLogEnabled,
        ref List<GroupCompletion>? deferred, out bool retryLeaderSlow, out bool fatalRollback, CancellationToken cancellationToken)
    {
        retryLeaderSlow = false; fatalRollback = false;
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { return refused; }

        var committed = false;
        List<GroupCompletion>? batchCommitted = null; List<GroupCompletion>? batchErrors = null; PendingGroupWrite? inFlightItem = null;
        try
        {
            var utcNow = NextWriteTimestamp(databaseKey, db); var nowMs = utcNow.ToUnixTimeMilliseconds();
            Span<byte> nowBuf = stackalloc byte[28];
            var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
            var writeOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, ref fastPatch, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, cancellationToken);
            if (writeOutcome is not StoredDocument doc) { return writeOutcome; }
            ObserveWriteTimestamp(databaseKey, doc.UpdatedAt);

            var opOutcome = BuildPendingWriteOp(OpLogKinds.DocumentUpdate, compiled.Schema.Name, doc, snapshotUtf8, dataBytes, nowUtf8);
            if (opOutcome is not PendingOp pendingOp) { return opOutcome switch { EngineValidationFailure tooLarge => tooLarge, PendingOp => new StorageFailure("Unexpected write op state.") }; }

            if (slot.GroupWrites.IsEmpty)
            {
                var commitOutcome = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, epoch, nowMs, nowUtf8, compiled.NameUtf8, cancellationToken);
                if (commitOutcome is int) { committed = true; return doc; }
                return MapWriteError(commitOutcome);
            }

            return CoalesceAndCommitLeaderBatchRaw(
                db, state, slot, databaseKey, doc, pendingOp, epoch, compiled.NameUtf8, opLogEnabled, nowMs, nowUtf8,
                ref deferred, out batchCommitted, out batchErrors, ref inFlightItem, out committed, out retryLeaderSlow, out fatalRollback, cancellationToken);
        }
        finally { if (!committed) { CleanupUncommittedRaw(db, state, inFlightItem, batchCommitted, batchErrors); } }
    }

    private WriteDocumentOutcome CoalesceAndCommitLeaderBatchRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        StoredDocument leaderDoc, PendingOp leaderOp, CollectionEpoch leaderEpoch, byte[] leaderCollectionUtf8,
        bool opLogEnabled, long nowMs, ReadOnlySpan<byte> nowUtf8,
        ref List<GroupCompletion>? deferred, out List<GroupCompletion> batchCommitted, out List<GroupCompletion>? batchErrors,
        ref PendingGroupWrite? inFlightItem, out bool committed, out bool retryLeaderSlow, out bool fatalRollback, CancellationToken cancellationToken)
    {
        committed = false; retryLeaderSlow = false; fatalRollback = false;
        var pendingOps = new List<PendingOp>(MaxGroupCommitBatch); var opEpochs = new List<CollectionEpoch>(MaxGroupCommitBatch);
        batchCommitted = new List<GroupCompletion>(MaxGroupCommitBatch - 1); batchErrors = null;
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
            inFlightItem = next;
            var itemUtcNow = NextWriteTimestamp(databaseKey, db); lastNowMs = itemUtcNow.ToUnixTimeMilliseconds();
            lastNowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(itemUtcNow, itemNowBuf);
            status = ExecuteDrainedGroupWrite(db, state, slot, databaseKey, next, opLogEnabled, itemUtcNow, itemNowBuf[..lastNowLen], pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, ref batchErrors, ref deferred);
            inFlightItem = null; drained++;
        }

        if (status != DrainedWriteStatus.Ok) { retryLeaderSlow = true; fatalRollback = status == DrainedWriteStatus.FatalStorage; return default; }

        var commitOutcome = CommitGroupOpsRaw(db, state, slot, databaseKey, pendingOps, opEpochs, sameEpoch, sameCollection, singleCollectionUtf8, lastNowMs, itemNowBuf[..lastNowLen], cancellationToken);
        if (commitOutcome is int)
        {
            committed = true;
            AppendBatchCompletions(ref deferred, batchCommitted); batchCommitted.Clear();
            if (batchErrors is not null) { AppendBatchCompletions(ref deferred, batchErrors); batchErrors.Clear(); }
            return leaderDoc;
        }

        var commitErr = MapWriteError(commitOutcome);
        AppendBatchErrorCompletions(ref deferred, batchCommitted, commitErr); batchCommitted.Clear();
        if (batchErrors is not null) { AppendBatchCompletions(ref deferred, batchErrors); batchErrors.Clear(); }
        return commitErr;
    }

    private void DrainGroupBatchesRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        bool opLogEnabled, bool exitLeaderAfterFirstBatch, ref List<GroupCompletion>? deferred)
    {
        var leaderExited = !exitLeaderAfterFirstBatch; var batches = 0;
        Span<byte> nowBuf = stackalloc byte[28];
        while (true)
        {
            if (slot.GroupWrites.IsEmpty)
            {
                if (!leaderExited) { slot.ExitGroupLeader(); leaderExited = true; if (!slot.GroupWrites.IsEmpty) { continue; } }
                return;
            }
            if (slot.State != HotState.Hot || slot.Catalog is null)
            { if (!leaderExited) { slot.ExitGroupLeader(); } slot.CancelPendingGroupWrites(); return; }

            PendingGroupWrite? firstClaimed = null;
            while (slot.GroupWrites.TryDequeue(out var candidate)) { if (candidate.TryClaimForExecution()) { firstClaimed = candidate; break; } }
            if (firstClaimed is null)
            {
                if (!leaderExited) { slot.ExitGroupLeader(); leaderExited = true; if (!slot.GroupWrites.IsEmpty) { continue; } }
                return;
            }
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out _))
            { if (!leaderExited) { slot.ExitGroupLeader(); } firstClaimed.AbortClaimedToSlowPath(); slot.CancelPendingGroupWrites(); return; }

            var pendingOps = new List<PendingOp>(MaxGroupCommitBatch); var opEpochs = new List<CollectionEpoch>(MaxGroupCommitBatch);
            var batchCommitted = new List<GroupCompletion>(MaxGroupCommitBatch); List<GroupCompletion>? batchErrors = null;
            var sameEpoch = true; var sameCollection = true; byte[]? singleCollectionUtf8 = null;
            var committed = false; var status = DrainedWriteStatus.Ok; PendingGroupWrite? inFlightItem = firstClaimed;
            try
            {
                var utcNow = NextWriteTimestamp(databaseKey, db); var nowMs = utcNow.ToUnixTimeMilliseconds();
                var nowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf);
                status = ExecuteDrainedGroupWrite(db, state, slot, databaseKey, firstClaimed, opLogEnabled, utcNow, nowBuf[..nowLen], pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, ref batchErrors, ref deferred);
                inFlightItem = null;

                var count = 1;
                while (status == DrainedWriteStatus.Ok && count < MaxGroupCommitBatch && slot.GroupWrites.TryDequeue(out var next))
                {
                    if (!next.TryClaimForExecution()) { continue; }
                    inFlightItem = next;
                    utcNow = NextWriteTimestamp(databaseKey, db); nowMs = utcNow.ToUnixTimeMilliseconds();
                    nowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf);
                    status = ExecuteDrainedGroupWrite(db, state, slot, databaseKey, next, opLogEnabled, utcNow, nowBuf[..nowLen], pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, ref batchErrors, ref deferred);
                    inFlightItem = null; count++;
                }

                if (status == DrainedWriteStatus.Ok)
                {
                    if (pendingOps.Count == 0)
                    {
                        SqliteRaw.RollbackQuietlyRaw(db, state); committed = true;
                        FlushDeferredGroupCompletions(batchErrors); batchErrors?.Clear();
                        FlushDeferredGroupCompletions(deferred); deferred?.Clear();
                    }
                    else
                    {
                        var commitOutcome = CommitGroupOpsRaw(db, state, slot, databaseKey, pendingOps, opEpochs, sameEpoch, sameCollection, singleCollectionUtf8, nowMs, nowBuf[..nowLen], CancellationToken.None);
                        if (commitOutcome is int)
                        {
                            committed = true;
                            FlushDeferredGroupCompletions(batchCommitted); batchCommitted.Clear();
                            FlushDeferredGroupCompletions(batchErrors); batchErrors?.Clear();
                            FlushDeferredGroupCompletions(deferred); deferred?.Clear();
                        }
                        else
                        {
                            var commitErr = MapWriteError(commitOutcome);
                            AppendBatchErrorCompletions(ref deferred, batchCommitted, commitErr); batchCommitted.Clear();
                            if (batchErrors is not null) { AppendBatchCompletions(ref deferred, batchErrors); batchErrors.Clear(); }
                        }
                    }
                }
            }
            finally { if (!committed) { CleanupUncommittedRaw(db, state, inFlightItem, batchCommitted, batchErrors); } }

            if (status != DrainedWriteStatus.Ok)
            {
                FlushDeferredGroupCompletions(deferred); deferred?.Clear();
                if (status == DrainedWriteStatus.FatalStorage) { if (!leaderExited) { slot.ExitGroupLeader(); } slot.CancelPendingGroupWrites(); return; }
            }
            if (!leaderExited && ++batches >= 8) { slot.ExitGroupLeader(); leaderExited = true; }
        }
    }

    private SqliteWriteOutcome CommitGroupOpsRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs, bool sameEpoch, bool sameCollection,
        byte[]? singleCollectionUtf8, long nowMs, ReadOnlySpan<byte> nowUtf8, CancellationToken cancellationToken)
    {
        if (pendingOps.Count == 1) { var singleOp = pendingOps[0]; return CommitSingleWriteRaw(db, state, slot, databaseKey, in singleOp, opEpochs[0], nowMs, nowUtf8, singleCollectionUtf8, cancellationToken); }
        return CommitBatchWriteRaw(db, state, slot, databaseKey, pendingOps, sameEpoch ? opEpochs[0] : CollectionEpoch.None, sameEpoch ? null : opEpochs, nowMs, nowUtf8, sameCollection ? singleCollectionUtf8 : default, cancellationToken);
    }

    private DrainedWriteStatus ExecuteDrainedGroupWrite(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey, PendingGroupWrite item,
        bool opLogEnabled, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8,
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs,
        ref bool sameEpoch, ref bool sameCollection, ref byte[]? singleCollectionUtf8,
        List<GroupCompletion> batchCommitted, ref List<GroupCompletion>? batchErrors, ref List<GroupCompletion>? deferred)
    {
        if (slot.State != HotState.Hot || slot.Catalog is null || slot.SchemaVersion != item.SchemaVersion || item.Compiled is not { } compiled)
        { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }

        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, compiled.Schema.Name, out var cachedEpoch);
        if (!hasEpoch && opLogEnabled) { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }
        var itemEpoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;

        if (!item.IsUpdate)
        {
            if (!item.HasPrepared) { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }
            if (item.Prepared.GetSourceUtf8Span().Length >= (_maxDocumentBytes >> 1))
            {
                _ = DocumentCodec.BuildSnapshotAndRawJsonForPrepared(compiled, item.Prepared, nowUtf8, out var preSnap, out var preBytes);
                if (preBytes > _maxDocumentBytes)
                {
                    var nowText = Encoding.UTF8.GetString(nowUtf8);
                    var actualBytes = EngineJson.DocumentValueBytesUtf8(item.Prepared.Id, nowText, nowText, new DocumentSnapshotUtf8(preSnap, preBytes));
                    if (actualBytes > _maxDocumentBytes) { AddDeferredCompletion(ref batchErrors, item, new EngineValidationFailure($"Document is {actualBytes} bytes; the maximum is {_maxDocumentBytes} bytes.")); return DrainedWriteStatus.Ok; }
                }
            }
            var writeOutcome = ExecuteInsertPreparedRaw(db, state, compiled, item.Prepared, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, CancellationToken.None);
            return RecordDrainedOutcome(compiled, item, OpLogKinds.DocumentInsert, writeOutcome, snapshotUtf8, dataBytes, nowUtf8, itemEpoch, pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, ref batchErrors, ref deferred);
        }

        if (item is not PendingGroupUpdate updateItem || updateItem.Id is not { } docId || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1))
        { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.Ok; }

        var updateOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, docId, ref updateItem.Patch, utcNow, nowUtf8, out var updSnapshotUtf8, out var updDataBytes, CancellationToken.None);
        if (updateOutcome is StoredDocument updatedDoc) { ObserveWriteTimestamp(databaseKey, updatedDoc.UpdatedAt); }
        return RecordDrainedOutcome(compiled, item, OpLogKinds.DocumentUpdate, updateOutcome, updSnapshotUtf8, updDataBytes, nowUtf8, itemEpoch, pendingOps, opEpochs, ref sameEpoch, ref sameCollection, ref singleCollectionUtf8, batchCommitted, ref batchErrors, ref deferred);
    }

    private DrainedWriteStatus RecordDrainedOutcome(
        CompiledCollection compiled, PendingGroupWrite item, string opKind,
        WriteDocumentOutcome writeOutcome, byte[]? snapshotUtf8, int dataBytes, ReadOnlySpan<byte> nowUtf8, CollectionEpoch itemEpoch,
        List<PendingOp> pendingOps, List<CollectionEpoch> opEpochs,
        ref bool sameEpoch, ref bool sameCollection, ref byte[]? singleCollectionUtf8,
        List<GroupCompletion> batchCommitted, ref List<GroupCompletion>? batchErrors, ref List<GroupCompletion>? deferred)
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
            AddDeferredCompletion(ref deferred, item, opError); return DrainedWriteStatus.RollbackBatch;
        }
        if (writeOutcome is StorageFailure) { item.AbortClaimedToSlowPath(); return DrainedWriteStatus.FatalStorage; }
        AddDeferredCompletion(ref batchErrors, item, writeOutcome); return DrainedWriteStatus.Ok;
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

    private ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowInsert(PendingGroupWrite pending, string databaseKey, string collectionName, JsonElement payload, string? explicitId, CancellationToken cancellationToken) =>
        pending.Completion.Task is { IsCompletedSuccessfully: true } done ? (done.Result is { } r ? ValueTask.FromResult(r) : InsertDocumentSlowAsync(databaseKey, collectionName, payload, explicitId, cancellationToken))
        : AwaitGroupOrSlowInsertAsync(pending.Completion.Task, databaseKey, collectionName, payload, explicitId, cancellationToken);

    private async ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowInsertAsync(Task<WriteDocumentOutcome?> completionTask, string databaseKey, string collectionName, JsonElement payload, string? explicitId, CancellationToken cancellationToken) =>
        await completionTask.ConfigureAwait(false) ?? await InsertDocumentSlowAsync(databaseKey, collectionName, payload, explicitId, cancellationToken).ConfigureAwait(false);

    private ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowUpdate(PendingGroupWrite pending, string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken) =>
        pending.Completion.Task is { IsCompletedSuccessfully: true } done ? (done.Result is { } r ? ValueTask.FromResult(r) : UpdateDocumentSlowAsync(databaseKey, collectionName, id, payload, partial: true, cancellationToken))
        : AwaitGroupOrSlowUpdateAsync(pending.Completion.Task, databaseKey, collectionName, id, payload, cancellationToken);

    private async ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowUpdateAsync(Task<WriteDocumentOutcome?> completionTask, string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken) =>
        await completionTask.ConfigureAwait(false) ?? await UpdateDocumentSlowAsync(databaseKey, collectionName, id, payload, partial: true, cancellationToken).ConfigureAwait(false);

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

    private static void AddDeferredCompletion(ref List<GroupCompletion>? deferred, PendingGroupWrite item, WriteDocumentOutcome outcome) =>
        (deferred ??= new List<GroupCompletion>(MaxGroupCommitBatch)).Add(new GroupCompletion(item, outcome));

    private static void AppendBatchCompletions(ref List<GroupCompletion>? deferred, List<GroupCompletion> batchCommitted)
    { if (batchCommitted.Count > 0) { (deferred ??= new List<GroupCompletion>(batchCommitted.Count)).AddRange(batchCommitted); } }

    private static void AppendBatchErrorCompletions(ref List<GroupCompletion>? deferred, List<GroupCompletion> batchCommitted, WriteDocumentOutcome errorOutcome)
    {
        if (batchCommitted.Count == 0) { return; }
        deferred ??= new List<GroupCompletion>(batchCommitted.Count);
        for (var i = 0; i < batchCommitted.Count; i++) { deferred.Add(new GroupCompletion(batchCommitted[i].Item, errorOutcome)); }
    }

    private static void AbortUncommittedBatch(List<GroupCompletion>? batchCommitted)
    { if (batchCommitted is not null) { for (var i = 0; i < batchCommitted.Count; i++) { batchCommitted[i].Item.AbortClaimedToSlowPath(); } } }

    private static void FlushDeferredGroupCompletions(List<GroupCompletion>? deferred)
    { if (deferred is not null) { for (var i = 0; i < deferred.Count; i++) { deferred[i].Item.Complete(deferred[i].Outcome); } } }
}
