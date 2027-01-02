using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct WriteDocumentWithBookmark(
    WriteDocumentOutcome Outcome,
    CausalBookmark Bookmark,
    bool HasBookmark,
    string? FormattedBookmark = null);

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
    public readonly bool FormatBookmark;
    public readonly CancellationToken CancellationToken;
    public readonly TaskCompletionSource<WriteDocumentOutcome?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? CommittedOriginNode;
    public long CommittedSeq;
    public long CommittedHlc;
    public string? CommittedFormattedBookmark;

    public PendingGroupWrite(string collectionName, string? id, JsonElement payload, int schemaVersion, CompiledCollection compiled, PreparedDocument prepared, CancellationToken cancellationToken, bool formatBookmark = false)
    { IsUpdate = false; CollectionName = collectionName; Id = id; Payload = payload; SchemaVersion = schemaVersion; Compiled = compiled; Prepared = prepared; HasPrepared = true; FormatBookmark = formatBookmark; CancellationToken = cancellationToken; }

    protected PendingGroupWrite(string collectionName, string id, JsonElement payload, int schemaVersion, CompiledCollection compiled, CancellationToken cancellationToken, bool formatBookmark = false)
    { IsUpdate = true; CollectionName = collectionName; Id = id; Payload = payload; SchemaVersion = schemaVersion; Compiled = compiled; FormatBookmark = formatBookmark; CancellationToken = cancellationToken; }

    public bool TryClaimForExecution() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
    public void CancelToSlowPath() { if (Interlocked.CompareExchange(ref _state, 2, 0) == 0) { Completion.TrySetResult(null); } }
    public void AbortClaimedToSlowPath() => Completion.TrySetResult(null);
    public void CompleteCanceled() => Completion.TrySetCanceled(CancellationToken);
    public void StampBookmark(string originNode, long seq, long hlc, string? formattedBookmark)
    {
        CommittedOriginNode = originNode;
        CommittedSeq = seq;
        CommittedHlc = hlc;
        CommittedFormattedBookmark = formattedBookmark;
    }
    public void Complete(WriteDocumentOutcome outcome) => Completion.TrySetResult(outcome);
}

public sealed partial class DocumentEngine
{
    private sealed class LocalEpochs(CollectionHistoryCache? histories)
    {
        public CollectionHistoryCache? Histories { get; } = histories;

        public Dictionary<string, CollectionEpoch> Known { get; } = new(StringComparer.Ordinal);

        public CollectionEpoch? Tombstone { get; set; }
    }

    private CollectionHistoryCache? HistoriesFor(string databaseKey) =>
        _hot.Peek(databaseKey) is { } slot ? slot.GetOrCreateCollectionHistories() : null;

    private void ForgetCollectionEpoch(string databaseKey, string collection)
    {
        if (_hot.Peek(databaseKey) is { } slot && slot.CollectionHistories is { } histories)
        {
            histories.Forget(collection);
        }
    }

    private bool TryGetCachedLocalEpoch(DbLeaseSlot slot, string databaseKey, string collection, out CollectionEpoch epoch) =>
        slot.GetOrCreateCollectionHistories().TryGetLocalEpoch(collection, TombstoneEpoch(databaseKey), out epoch);

    private async ValueTask<CollectionEpochOutcome> LocalEpochAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        string collection,
        LocalEpochs epochs,
        CancellationToken cancellationToken)
    {
        if (epochs.Known.TryGetValue(collection, out var known))
        {
            return known;
        }

        var history = await OpLogApplier.ReadHistoryAsync(conn, tx, collection, epochs.Histories, cancellationToken).ConfigureAwait(false);
        if (history is StorageFailure historyFailure)
        {
            return historyFailure;
        }

        if (epochs.Tombstone is null)
        {
            var read = await LocalTombstoneEpochAsync(databaseKey, epochs.Histories, cancellationToken).ConfigureAwait(false);
            if (read is StorageFailure tombstoneFailure)
            {
                return tombstoneFailure;
            }

            epochs.Tombstone = read switch
            {
                CollectionEpoch found => found,
                StorageFailure => CollectionEpoch.None,
            };
        }

        var deleted = epochs.Tombstone ?? CollectionEpoch.None;
        var epoch = history switch
        {
            CollectionHistory read when read.EpochDrop.CompareTo(deleted) >= 0 => read.EpochDrop,
            CollectionHistory => deleted,
            StorageFailure => deleted,
        };
        epochs.Known[collection] = epoch;
        return epoch;
    }

    private async ValueTask<CollectionEpochOutcome> LocalTombstoneEpochAsync(string databaseKey, CollectionHistoryCache? histories, CancellationToken cancellationToken)
    {
        var version = TombstoneEpoch(databaseKey);
        if (histories?.FindTombstone(version) is { } cached)
        {
            return cached;
        }

        var read = await GetDatabaseTombstoneAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        CollectionEpochOutcome outcome = read switch
        {
            DatabaseTombstone tombstone => new CollectionEpoch(tombstone.Hlc, tombstone.OriginNode),
            DatabaseTombstoneMissing => CollectionEpoch.None,
            StorageFailure failure => failure,
        };
        if (histories is not null && outcome is CollectionEpoch epoch)
        {
            histories.StoreTombstone(version, epoch);
        }

        return outcome;
    }

    private struct DeferredCommitBuffer
    {
        public List<OpLogEntry>? FirstEntries;
        public long FirstRestoreEpoch;
        public List<OpLogEntry>? SecondEntries;
        public long SecondRestoreEpoch;
        public List<(List<OpLogEntry> Entries, long RestoreEpoch)>? Extra;

        public void Add(List<OpLogEntry>? entries, long restoreEpoch)
        {
            if (entries is not { Count: > 0 }) { return; }
            if (FirstEntries is null) { FirstEntries = entries; FirstRestoreEpoch = restoreEpoch; return; }
            if (SecondEntries is null) { SecondEntries = entries; SecondRestoreEpoch = restoreEpoch; return; }
            (Extra ??= []).Add((entries, restoreEpoch));
        }
    }

    private void FlushDeferredLocalCommits(string databaseKey, ref DeferredCommitBuffer deferredCommits)
    {
        if (deferredCommits.FirstEntries is { Count: > 0 } first)
        {
            deferredCommits.FirstEntries = null;
            _ = RaiseLocalCommit(databaseKey, first, 0, deferredCommits.FirstRestoreEpoch);
        }

        if (deferredCommits.SecondEntries is { Count: > 0 } second)
        {
            deferredCommits.SecondEntries = null;
            _ = RaiseLocalCommit(databaseKey, second, 0, deferredCommits.SecondRestoreEpoch);
        }

        if (deferredCommits.Extra is { Count: > 0 } extra)
        {
            deferredCommits.Extra = null;
            for (var i = 0; i < extra.Count; i++)
            {
                _ = RaiseLocalCommit(databaseKey, extra[i].Entries, 0, extra[i].RestoreEpoch);
            }
        }
    }

    private SqliteWriteOutcome CommitSingleWriteRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        in PendingOp op,
        CollectionEpoch epoch,
        long nowMs,
        ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> collectionUtf8,
        ref DeferredCommitBuffer deferredCommits,
        out long committedSeq,
        out long committedHlc,
        CancellationToken cancellationToken,
        bool checkQueueLease = false)
    {
        committedSeq = 0;
        committedHlc = 0;
        if (LocalCommitRefusal(databaseKey) is { } refused)
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return refused;
        }

        if (NeedsStrongPath(databaseKey))
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return new SqliteBusy(StrongUnavailableDetail);
        }

        List<OpLogEntry>? entries = null;
        long maxSeq = 0;
        long maxHlc = 0;
        if (IsDatabaseOpLogPersistenceEnabled(databaseKey))
        {
            if (HasLocalCommitListeners) { entries = new List<OpLogEntry>(1); }
            var appended = OpLogWriter.AppendLocalSingleRaw(db, state, nodeId, Clock, in op, epoch, nowMs, nowUtf8, collectionUtf8, entries, out maxSeq, out maxHlc, cancellationToken, compressPayload: CompactStorageEnabled);
            if (appended is not int)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                return appended;
            }
        }
        else if (HasLocalCommitListeners)
        {
            entries = [OpLogWriter.CreateTransientEntry(nodeId, Clock, in op, epoch, Encoding.UTF8.GetString(nowUtf8), timeProvider)];
        }

        var outcome = FinalizeCommitRaw(db, state, slot, databaseKey, entries, maxSeq, maxHlc, ref deferredCommits, cancellationToken, checkQueueLease);
        if (outcome is int)
        {
            committedSeq = maxSeq;
            committedHlc = maxHlc;
        }

        return outcome;
    }

    private SqliteWriteOutcome CommitBatchWriteRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        List<PendingOp> ops,
        CollectionEpoch singleEpoch,
        IReadOnlyList<CollectionEpoch>? epochs,
        long nowMs,
        ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> singleCollectionUtf8,
        ref DeferredCommitBuffer deferredCommits,
        out long committedSeq,
        out long committedHlc,
        CancellationToken cancellationToken,
        bool checkQueueLease = false)
    {
        committedSeq = 0;
        committedHlc = 0;
        if (LocalCommitRefusal(databaseKey) is { } refused)
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return refused;
        }

        if (NeedsStrongPath(databaseKey))
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return new SqliteBusy(StrongUnavailableDetail);
        }

        List<OpLogEntry>? entries = null;
        long maxSeq = 0;
        long maxHlc = 0;
        if (IsDatabaseOpLogPersistenceEnabled(databaseKey))
        {
            if (HasLocalCommitListeners) { entries = new List<OpLogEntry>(ops.Count); }
            var appended = OpLogWriter.AppendLocalBatchRaw(db, state, nodeId, Clock, ops, singleEpoch, epochs, nowMs, nowUtf8, singleCollectionUtf8, entries, out maxSeq, out maxHlc, cancellationToken, compressPayload: CompactStorageEnabled);
            if (appended is not int)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                return appended;
            }
        }
        else if (HasLocalCommitListeners && ops.Count > 0)
        {
            entries = OpLogWriter.CreateTransientEntries(nodeId, Clock, ops, singleEpoch, epochs, Encoding.UTF8.GetString(nowUtf8), timeProvider);
        }

        var outcome = FinalizeCommitRaw(db, state, slot, databaseKey, entries, maxSeq, maxHlc, ref deferredCommits, cancellationToken, checkQueueLease);
        if (outcome is int)
        {
            committedSeq = maxSeq;
            committedHlc = maxHlc;
        }

        return outcome;
    }

    private SqliteWriteOutcome FinalizeCommitRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        List<OpLogEntry>? entries,
        long maxSeq,
        long maxHlc,
        ref DeferredCommitBuffer deferredCommits,
        CancellationToken cancellationToken,
        bool checkQueueLease = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (checkQueueLease && !IsQueueCommitAllowed(databaseKey))
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return new SqliteBusy(QueueOwnerUnavailableDetail);
        }
        var commit = SqliteRaw.CommitRaw(db, state);
        if (commit is not int rows)
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return commit;
        }

        slot.BumpWriteEpoch();
        if (maxSeq > 0) { slot.UpdateOriginWatermark(nodeId, maxSeq, maxHlc); }
        deferredCommits.Add(entries, slot.RestoreEpoch);
        return rows;
    }

    public string? TryGetFormattedLocalBookmark(string databaseKey) =>
        _hot.Peek(databaseKey) is { } slot ? slot.TryGetLatestFormattedLocalBookmark(nodeId) : null;

    public ValueTask<WriteDocumentOutcome> InsertDocumentUtf8Async(
        string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentOutcome>(cancellationToken); }
        if (TryInsertDocumentUtf8Fast(databaseKey, collectionName, payloadUtf8, explicitId, formatBookmark: false, cancellationToken, out var fastTask))
        {
            return fastTask.IsCompletedSuccessfully ? ValueTask.FromResult(fastTask.Result.Outcome) : UnwrapWriteOutcomeAsync(fastTask);
        }
        return UnwrapWriteOutcomeAsync(InsertDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken));
    }

    public ValueTask<WriteDocumentWithBookmark> InsertDocumentUtf8WithBookmarkAsync(
        string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentWithBookmark>(cancellationToken); }
        return TryInsertDocumentUtf8Fast(databaseKey, collectionName, payloadUtf8, explicitId, formatBookmark: true, cancellationToken, out var fastTask)
            ? fastTask : InsertDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken);
    }

    public ValueTask<WriteDocumentOutcome> UpdateDocumentUtf8Async(
        string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8, bool partial = true, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage)); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentOutcome>(cancellationToken); }
        if (partial && TryUpdateDocumentUtf8Fast(databaseKey, collectionName, id, payloadUtf8, formatBookmark: false, cancellationToken, out var fastTask))
        {
            return fastTask.IsCompletedSuccessfully ? ValueTask.FromResult(fastTask.Result.Outcome) : UnwrapWriteOutcomeAsync(fastTask);
        }
        return UnwrapWriteOutcomeAsync(UpdateDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, id, payloadUtf8, partial, cancellationToken));
    }

    public ValueTask<WriteDocumentWithBookmark> UpdateDocumentUtf8WithBookmarkAsync(
        string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8, bool partial = true, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult(new WriteDocumentWithBookmark(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage), default, false)); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentWithBookmark>(cancellationToken); }
        return partial && TryUpdateDocumentUtf8Fast(databaseKey, collectionName, id, payloadUtf8, formatBookmark: true, cancellationToken, out var fastTask)
            ? fastTask : UpdateDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, id, payloadUtf8, partial, cancellationToken);
    }

    private static async ValueTask<WriteDocumentOutcome> UnwrapWriteOutcomeAsync(ValueTask<WriteDocumentWithBookmark> task) =>
        (await task.ConfigureAwait(false)).Outcome;

    private async ValueTask<WriteDocumentWithBookmark> InsertDocumentUtf8FallbackWithBookmarkAsync(
        string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadUtf8); }
        catch (JsonException ex) { return new WriteDocumentWithBookmark(new EngineValidationFailure($"Invalid JSON payload: {ex.Message}"), default, false); }
        using (doc) { return new WriteDocumentWithBookmark(await InsertDocumentAsync(databaseKey, collectionName, doc.RootElement, explicitId, cancellationToken).ConfigureAwait(false), default, false); }
    }

    private async ValueTask<WriteDocumentWithBookmark> UpdateDocumentUtf8FallbackWithBookmarkAsync(
        string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8, bool partial, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadUtf8); }
        catch (JsonException ex) { return new WriteDocumentWithBookmark(new EngineValidationFailure($"Invalid JSON payload: {ex.Message}"), default, false); }
        using (doc) { return new WriteDocumentWithBookmark(await UpdateDocumentAsync(databaseKey, collectionName, id, doc.RootElement, partial, cancellationToken).ConfigureAwait(false), default, false); }
    }

    private bool TryInsertDocumentUtf8Fast(
        string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId,
        bool formatBookmark, CancellationToken cancellationToken, out ValueTask<WriteDocumentWithBookmark> task)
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
                        if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { task = ValueTask.FromResult(new WriteDocumentWithBookmark(new CollectionNotFound(collectionName), default, false)); return true; }
                        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId)) { task = ValueTask.FromResult(new WriteDocumentWithBookmark(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage), default, false)); return true; }
                        var ulidNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                        try
                        {
                            if (DocumentCodec.TryPrepareTypedInsertUtf8(fastCompiled, explicitId, payloadUtf8, timeProvider, out var preparedOutcome, unixTimeMs: ulidNowMs, reuseScratch: true))
                            {
                                if (preparedOutcome is DocumentValidationError invalid) { task = ValueTask.FromResult(new WriteDocumentWithBookmark(new EngineValidationFailure(invalid.Message), default, false)); return true; }
                                var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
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
                                            var leaderOutcome = InsertPreparedAndCommitOrCoalesceRaw(
                                                writer.Handle, writer.State, slot, databaseKey, fastCompiled, prepared,
                                                epoch, opLogEnabled, formatBookmark, scratch, ref deferredCommits, out var retryLeaderSlow, out var fatalRollback, out var leaderSeq, out var leaderHlc, out var leaderFormattedBookmark, cancellationToken);
                                            if (CompleteLeaderOrRetry(writer.Handle, writer.State, slot, databaseKey, opLogEnabled, retryLeaderSlow, fatalRollback, ref faulted, scratch, ref deferredCommits))
                                            {
                                                task = ValueTask.FromResult(leaderSeq > 0
                                                    ? new WriteDocumentWithBookmark(leaderOutcome, new CausalBookmark(nodeId, leaderSeq, leaderHlc), true, leaderFormattedBookmark)
                                                    : new WriteDocumentWithBookmark(leaderOutcome, default, false));
                                                return true;
                                            }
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
            finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, scratch, ref deferredCommits); }
            task = default; return false;
        }

        PendingGroupWrite? pending = null;
        try
        {
            var schemaVersion = slot.SchemaVersion;
            if (!cancellationToken.IsCancellationRequested
                && slot.State == HotState.Hot && slot.Catalog is { } hotCat
                && hotCat.TryGetCollection(collectionName, out var fastCol) && fastCol.Schema.Mode != CollectionMode.Schemaless
                && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _))
                && (explicitId is null || Identifiers.IsValidDocumentId(explicitId)))
            {
                var ulidNowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                if (DocumentCodec.TryPrepareTypedInsertUtf8(fastCol, explicitId, payloadUtf8, timeProvider, out var preparedOutcome, unixTimeMs: ulidNowMs, reuseScratch: false))
                {
                    if (preparedOutcome is DocumentValidationError invalid) { task = ValueTask.FromResult(new WriteDocumentWithBookmark(new EngineValidationFailure(invalid.Message), default, false)); return true; }
                    if (preparedOutcome is PreparedDocument prepared)
                    {
                        pending = new PendingGroupWrite(collectionName, explicitId, default, schemaVersion, fastCol, prepared, cancellationToken, formatBookmark);
                        slot.GroupWrites.Enqueue(pending);
                    }
                }
            }
        }
        finally { slot.ExitReader(); }

        if (pending is not null)
        {
            TryPromoteOrCancelWaiter(slot, databaseKey, pending);
            task = AwaitGroupOrSlowInsertUtf8(pending, databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken);
            return true;
        }
        task = default; return false;
    }

    private bool TryUpdateDocumentUtf8Fast(
        string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8,
        bool formatBookmark, CancellationToken cancellationToken, out ValueTask<WriteDocumentWithBookmark> task)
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
                        if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { task = ValueTask.FromResult(new WriteDocumentWithBookmark(new CollectionNotFound(collectionName), default, false)); return true; }
                        if (fastCompiled.Schema.Mode != CollectionMode.Schemaless
                            && (!fastCompiled.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                            && TryCompileFastDirectPatchUtf8(fastCompiled, payloadUtf8, out var fastPatch)
                            && TryRunLeaderUpdate(slot, databaseKey, collectionName, fastCompiled, id, ref fastPatch, formatBookmark, ref releaseSlot, scratch, ref deferredCommits, ref faulted, cancellationToken, out var leaderOutcome, out var leaderSeq, out var leaderHlc, out var leaderFormattedBookmark))
                        {
                            task = ValueTask.FromResult(leaderSeq > 0
                                ? new WriteDocumentWithBookmark(leaderOutcome, new CausalBookmark(nodeId, leaderSeq, leaderHlc), true, leaderFormattedBookmark)
                                : new WriteDocumentWithBookmark(leaderOutcome, default, false));
                            return true;
                        }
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
            if (!cancellationToken.IsCancellationRequested
                && slot.State == HotState.Hot && slot.Catalog is { } hotCat
                && hotCat.TryGetCollection(collectionName, out var fastCol) && fastCol.Schema.Mode != CollectionMode.Schemaless
                && (!fastCol.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                && (!IsDatabaseOpLogPersistenceEnabled(databaseKey) || TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out _))
                && TryCompileFastDirectPatchUtf8(fastCol, payloadUtf8, out var fastPatch))
            {
                pending = new PendingGroupUpdate(collectionName, id, default, schemaVersion, fastCol, fastPatch, cancellationToken, formatBookmark);
                slot.GroupWrites.Enqueue(pending);
            }
        }
        finally { slot.ExitReader(); }

        if (pending is not null)
        {
            TryPromoteOrCancelWaiter(slot, databaseKey, pending);
            task = AwaitGroupOrSlowUpdateUtf8(pending, databaseKey, collectionName, id, payloadUtf8, cancellationToken);
            return true;
        }
        task = default; return false;
    }

    private bool TryInsertGatedRaw(
        string databaseKey, string collectionName, JsonElement payload, string? explicitId,
        GateLease lease, CancellationToken cancellationToken, out WriteDocumentOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var scratch = RentGroupScratch();
        var deferredCommits = default(DeferredCommitBuffer);
        DbLeaseSlot? releaseSlot = null; var faulted = false; var succeeded = false; outcome = default;
        try
        {
            try
            {
                if (slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { outcome = new CollectionNotFound(collectionName); succeeded = true; return true; }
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
                                { outcome = leaderOutcome; succeeded = true; return true; }
                            }
                            catch { faulted = true; slot.ExitGroupLeader(); throw; }
                        }
                    }
                }
            }
            finally { slot.ExitReader(); if (succeeded) { lease.Dispose(); } }
        }
        finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, scratch, ref deferredCommits, gateReleased: succeeded); }
        return false;
    }

    private bool TryUpdateGatedRaw(
        string databaseKey, string collectionName, string id, JsonElement payload,
        GateLease lease, CancellationToken cancellationToken, out WriteDocumentOutcome outcome)
    {
        if (CheckPayloadText(payload) is not null) { outcome = default; return false; }
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var scratch = RentGroupScratch();
        var deferredCommits = default(DeferredCommitBuffer);
        DbLeaseSlot? releaseSlot = null; var faulted = false; var succeeded = false; outcome = default;
        try
        {
            try
            {
                if (slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { outcome = new CollectionNotFound(collectionName); succeeded = true; return true; }
                    if (fastCompiled.Schema.Mode != CollectionMode.Schemaless
                        && (!fastCompiled.HasUniqueGroups || slot.DisplacedUniquesState == 1)
                        && TryCompileFastDirectPatch(fastCompiled, payload, out var fastPatch)
                        && TryRunLeaderUpdate(slot, databaseKey, collectionName, fastCompiled, id, ref fastPatch, formatBookmark: false, ref releaseSlot, scratch, ref deferredCommits, ref faulted, cancellationToken, out var leaderOutcome, out _, out _, out _))
                    { outcome = leaderOutcome; succeeded = true; return true; }
                }
            }
            finally { slot.ExitReader(); if (succeeded) { lease.Dispose(); } }
        }
        finally { FinishLeaderSession(databaseKey, releaseSlot, faulted, scratch, ref deferredCommits, gateReleased: succeeded); }
        return false;
    }

    private WriteDocumentWithBookmark CompleteGroupWaiter(string databaseKey, PendingGroupWrite pending, WriteDocumentOutcome outcome)
    {
        if (pending.CommittedSeq > 0 && pending.CommittedOriginNode is { } origin)
        {
            GroupCommitBookmarkObserver?.Invoke(databaseKey, origin, pending.CommittedSeq, pending.CommittedHlc);
            return new WriteDocumentWithBookmark(outcome, new CausalBookmark(origin, pending.CommittedSeq, pending.CommittedHlc), true, pending.CommittedFormattedBookmark);
        }
        return new WriteDocumentWithBookmark(outcome, default, false);
    }

    private ValueTask<WriteDocumentWithBookmark> AwaitGroupOrSlowInsertUtf8(PendingGroupWrite pending, string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId, CancellationToken cancellationToken) =>
        pending.Completion.Task is { IsCompletedSuccessfully: true } done
            ? (done.Result is { } r ? ValueTask.FromResult(CompleteGroupWaiter(databaseKey, pending, r)) : InsertDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken))
            : AwaitGroupOrSlowInsertUtf8Async(pending, databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken);

    private async ValueTask<WriteDocumentWithBookmark> AwaitGroupOrSlowInsertUtf8Async(PendingGroupWrite pending, string databaseKey, string collectionName, ReadOnlyMemory<byte> payloadUtf8, string? explicitId, CancellationToken cancellationToken) =>
        await pending.Completion.Task.ConfigureAwait(false) is { } r
            ? CompleteGroupWaiter(databaseKey, pending, r)
            : await InsertDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, payloadUtf8, explicitId, cancellationToken).ConfigureAwait(false);

    private ValueTask<WriteDocumentWithBookmark> AwaitGroupOrSlowUpdateUtf8(PendingGroupWrite pending, string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8, CancellationToken cancellationToken) =>
        pending.Completion.Task is { IsCompletedSuccessfully: true } done
            ? (done.Result is { } r ? ValueTask.FromResult(CompleteGroupWaiter(databaseKey, pending, r)) : UpdateDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, id, payloadUtf8, partial: true, cancellationToken))
            : AwaitGroupOrSlowUpdateUtf8Async(pending, databaseKey, collectionName, id, payloadUtf8, cancellationToken);

    private async ValueTask<WriteDocumentWithBookmark> AwaitGroupOrSlowUpdateUtf8Async(PendingGroupWrite pending, string databaseKey, string collectionName, string id, ReadOnlyMemory<byte> payloadUtf8, CancellationToken cancellationToken) =>
        await pending.Completion.Task.ConfigureAwait(false) is { } r
            ? CompleteGroupWaiter(databaseKey, pending, r)
            : await UpdateDocumentUtf8FallbackWithBookmarkAsync(databaseKey, collectionName, id, payloadUtf8, partial: true, cancellationToken).ConfigureAwait(false);

    private ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowInsert(PendingGroupWrite pending, string databaseKey, string collectionName, JsonElement payload, string? explicitId, CancellationToken cancellationToken) =>
        pending.Completion.Task is { IsCompletedSuccessfully: true } done
            ? (done.Result is { } r ? ValueTask.FromResult(CompleteGroupWaiter(databaseKey, pending, r).Outcome) : InsertDocumentSlowAsync(databaseKey, collectionName, payload, explicitId, cancellationToken))
            : AwaitGroupOrSlowInsertAsync(pending, databaseKey, collectionName, payload, explicitId, cancellationToken);

    private async ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowInsertAsync(PendingGroupWrite pending, string databaseKey, string collectionName, JsonElement payload, string? explicitId, CancellationToken cancellationToken) =>
        await pending.Completion.Task.ConfigureAwait(false) is { } r
            ? CompleteGroupWaiter(databaseKey, pending, r).Outcome
            : await InsertDocumentSlowAsync(databaseKey, collectionName, payload, explicitId, cancellationToken).ConfigureAwait(false);

    private ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowUpdate(PendingGroupWrite pending, string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken) =>
        pending.Completion.Task is { IsCompletedSuccessfully: true } done
            ? (done.Result is { } r ? ValueTask.FromResult(CompleteGroupWaiter(databaseKey, pending, r).Outcome) : UpdateDocumentSlowAsync(databaseKey, collectionName, id, payload, partial: true, cancellationToken))
            : AwaitGroupOrSlowUpdateAsync(pending, databaseKey, collectionName, id, payload, cancellationToken);

    private async ValueTask<WriteDocumentOutcome> AwaitGroupOrSlowUpdateAsync(PendingGroupWrite pending, string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken) =>
        await pending.Completion.Task.ConfigureAwait(false) is { } r
            ? CompleteGroupWaiter(databaseKey, pending, r).Outcome
            : await UpdateDocumentSlowAsync(databaseKey, collectionName, id, payload, partial: true, cancellationToken).ConfigureAwait(false);
}
