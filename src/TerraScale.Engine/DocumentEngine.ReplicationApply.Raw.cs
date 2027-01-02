using System.Collections;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct RawBatchApplied;
    private readonly record struct RawBatchFallback;
    private readonly union RawBatchOutcome(RawBatchApplied, RawBatchFallback, StorageFailure);

    private readonly record struct CleanBatchApplied(int End);
    private readonly record struct CleanBatchFallback;
    private readonly union CleanBatchOutcome(CleanBatchApplied, CleanBatchFallback, StorageFailure);

    private const string RawOpExistsSql = "SELECT 1 FROM _ts_oplog WHERE op_id = ?1 LIMIT 1;";
    private const string RawDocVersionSql = "SELECT hlc, origin_node, deleted FROM _ts_doc_versions WHERE collection = ?1 AND doc_id = ?2 LIMIT 1;";
    private const string RawUpsertDocVersionSql = """
        INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted)
        VALUES (?1, ?2, ?3, ?4, ?5)
        ON CONFLICT(collection, doc_id) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted = excluded.deleted;
        """;
    private const string RawInsertOpLogSql = """
        INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin)
        VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10);
        """;
    private const string RawUpsertWatermarkSql = """
        INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at)
        VALUES (?1, ?2, ?3, ?4)
        ON CONFLICT(origin_node) DO UPDATE SET max_seq = MAX(max_seq, excluded.max_seq), max_hlc = MAX(max_hlc, excluded.max_hlc), updated_at = excluded.updated_at;
        """;
    private const string RawSelectPeerCursorSql = "SELECT last_seq FROM _ts_peer_cursors WHERE peer_node = ?1 LIMIT 1;";
    private const string RawUpsertPeerCursorSql = """
        INSERT INTO _ts_peer_cursors (peer_node, last_seq, updated_at)
        VALUES (?1, ?2, ?3)
        ON CONFLICT(peer_node) DO UPDATE SET last_seq = MAX(last_seq, excluded.last_seq), updated_at = excluded.updated_at;
        """;
    private const string RawCheckForeignSkipSql = "SELECT 1 FROM _ts_oplog WHERE op_id = ?1 AND origin_node <> ?2 LIMIT 1;";

    private sealed class OpLogEntrySlice(IReadOnlyList<OpLogEntry> source, int offset, int count) : IReadOnlyList<OpLogEntry>
    {
        public int Count => count;
        public OpLogEntry this[int index] => source[offset + index];
        public IEnumerator<OpLogEntry> GetEnumerator() { for (var i = 0; i < count; i++) { yield return source[offset + i]; } }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static bool IsNonDecreasingSeq(IReadOnlyList<OpLogEntry> entries)
    {
        var prev = long.MinValue;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { } entry)
            {
                if (entry.Seq < prev) { return false; }
                prev = entry.Seq;
            }
        }
        return true;
    }

    private async ValueTask<ApplyRemoteBatchOutcome> ApplyRemoteBatchChunkedAsync(
        string databaseKey, IReadOnlyList<OpLogEntry> entries, long sourceRestoreEpoch, string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance, IReadOnlyList<OpLogSkip> skipped, long tombstoneHlc, long tombstoneEpoch, CancellationToken cancellationToken)
    {
        var appliedCount = 0;
        var duplicateCount = 0;
        var supersededCount = 0;
        var deferredCount = 0;
        var parkedCount = 0;
        long lastProcessedSeq = 0;
        long committedPeerCursor = 0;
        ApplyRemoteOpOutcome? lastOutcome = null;
        string? stallReason = null;
        var appliedEntries = new List<OpLogEntry>(entries.Count);

        for (var offset = 0; offset < entries.Count; offset += MaxCleanBatchOps)
        {
            var chunk = new OpLogEntrySlice(entries, offset, Math.Min(MaxCleanBatchOps, entries.Count - offset));
            var chunkOutcome = await ApplyRemoteBatchGatedAsync(
                databaseKey, chunk, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, skipped, tombstoneHlc, tombstoneEpoch, cancellationToken).ConfigureAwait(false);
            switch (chunkOutcome)
            {
                case ApplyRemoteBatchResult chunkResult:
                    appliedCount += chunkResult.AppliedCount;
                    duplicateCount += chunkResult.DuplicateCount;
                    supersededCount += chunkResult.SupersededCount;
                    deferredCount += chunkResult.DeferredCount;
                    parkedCount += chunkResult.ParkedCount;
                    if (chunkResult.LastProcessedSourceSeq > 0) { lastProcessedSeq = chunkResult.LastProcessedSourceSeq; }
                    if (chunkResult.CommittedPeerCursor > committedPeerCursor) { committedPeerCursor = chunkResult.CommittedPeerCursor; }
                    if (chunkResult.LastOutcome is not null) { lastOutcome = chunkResult.LastOutcome; }
                    if (chunkResult.StallReason is not null) { stallReason = chunkResult.StallReason; }
                    if (chunkResult.AppliedEntries.Count > 0) { appliedEntries.AddRange(chunkResult.AppliedEntries); }
                    if (chunkResult.DeferredCount > 0)
                    {
                        return new ApplyRemoteBatchResult(appliedCount, duplicateCount, supersededCount, deferredCount, lastProcessedSeq, appliedEntries)
                        {
                            LastOutcome = lastOutcome, ParkedCount = parkedCount, StallReason = stallReason, CommittedPeerCursor = committedPeerCursor,
                        };
                    }
                    break;
                case ApplyRemoteBatchPartial partial:
                    appliedCount += partial.Applied.AppliedCount;
                    duplicateCount += partial.Applied.DuplicateCount;
                    supersededCount += partial.Applied.SupersededCount;
                    deferredCount += partial.Applied.DeferredCount;
                    parkedCount += partial.Applied.ParkedCount;
                    if (partial.Applied.LastProcessedSourceSeq > 0) { lastProcessedSeq = partial.Applied.LastProcessedSourceSeq; }
                    if (partial.Applied.CommittedPeerCursor > committedPeerCursor) { committedPeerCursor = partial.Applied.CommittedPeerCursor; }
                    if (partial.Applied.LastOutcome is not null) { lastOutcome = partial.Applied.LastOutcome; }
                    if (partial.Applied.StallReason is not null) { stallReason = partial.Applied.StallReason; }
                    if (partial.Applied.AppliedEntries.Count > 0) { appliedEntries.AddRange(partial.Applied.AppliedEntries); }
                    var partialAccumulated = new ApplyRemoteBatchResult(appliedCount, duplicateCount, supersededCount, deferredCount, lastProcessedSeq, appliedEntries)
                    {
                        LastOutcome = lastOutcome, ParkedCount = parkedCount, StallReason = stallReason, CommittedPeerCursor = committedPeerCursor,
                    };
                    return new ApplyRemoteBatchPartial(partialAccumulated, partial.Failure);
                case StorageFailure failure:
                    if (appliedEntries.Count > 0)
                    {
                        var soFar = new ApplyRemoteBatchResult(appliedCount, duplicateCount, supersededCount, deferredCount, lastProcessedSeq, appliedEntries)
                        {
                            LastOutcome = lastOutcome, ParkedCount = parkedCount, StallReason = stallReason, CommittedPeerCursor = committedPeerCursor,
                        };
                        return new ApplyRemoteBatchPartial(soFar, failure);
                    }
                    return failure;
            }
        }

        return new ApplyRemoteBatchResult(appliedCount, duplicateCount, supersededCount, deferredCount, lastProcessedSeq, appliedEntries)
        {
            LastOutcome = lastOutcome, ParkedCount = parkedCount, StallReason = stallReason, CommittedPeerCursor = committedPeerCursor,
        };
    }

    private RawBatchOutcome TryApplyCleanBatchRaw(
        DbLeaseSlot slot, RemoteBatchTally tally, string databaseKey, IReadOnlyList<OpLogEntry> entries,
        string? sourcePeerNode, PeerCursorAdvance cursorAdvance, IReadOnlyList<OpLogSkip> skipped, CancellationToken cancellationToken)
    {
        if (entries.Count is 0 or > MaxCleanBatchOps
            || slot.DeferredOpsState != DeferredOpsState.None
            || slot.Catalog is not { } catalog
            || slot.CollectionHistories is not { } histories)
        {
            return new RawBatchFallback();
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not { } entry) { continue; }
            if (entry.Kind is not (OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
                || OpLogApplier.Validate(entry) is not null
                || entry.DocId is not { } docId
                || !Identifiers.IsValidDocumentId(docId)
                || !catalog.TryGetCollection(entry.Collection, out var compiled)
                || compiled.HasUniqueGroups
                || histories.Find(entry.Collection) is not { } history
                || !PassesIncarnationFast(entry, history))
            {
                return new RawBatchFallback();
            }
        }

        if (!TryRentDedicatedRawWriter(slot, out var writer)) { return new RawBatchFallback(); }
        using (writer)
        {
            return ExecuteCleanBatchRaw(writer.Handle, writer.State, slot, catalog, tally, databaseKey, entries, sourcePeerNode, cursorAdvance, skipped, cancellationToken);
        }
    }

    private RawBatchOutcome ExecuteCleanBatchRaw(
        sqlite3 db, RawHandleState state, DbLeaseSlot slot, CompiledSchemaCatalog catalog, RemoteBatchTally tally,
        string databaseKey, IReadOnlyList<OpLogEntry> entries, string? sourcePeerNode, PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip> skipped, CancellationToken cancellationToken)
    {
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var beginFailure)) { return beginFailure; }

        var committed = false;
        var compactStorage = CompactStorageEnabled;
        List<(string Collection, ulong DictId)>? stagedDicts = null;
        var watermarks = new WatermarkAccumulator();
        var staged = new List<(OpLogEntry Entry, long LocalSeq, bool Duplicate)>(entries.Count);
        var appliedAny = false;
        long lastSourceSeq = 0;
        var processedCount = 0;
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());

        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if ((i & 31) == 0 && i > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                if (entries[i] is not { } entry) { continue; }

                Clock.Observe(entry.Hlc);
                if (RawOpExists(db, state, entry.OpId, out var exists) is { } err) { return MapRawStepOutcome(err); }
                if (exists) { staged.Add((entry, 0L, true)); processedCount++; lastSourceSeq = entry.Seq; continue; }

                var docId = entry.DocId!;
                if (RawCheckIncomingWins(db, state, entry, docId, out var incomingWins) is { } vErr) { return MapRawStepOutcome(vErr); }
                if (!incomingWins) { return new RawBatchFallback(); }
                if (!catalog.TryGetCollection(entry.Collection, out var compiled)) { return new RawBatchFallback(); }
                if (!OpLogApplier.TryParseSnapshotPayload(entry.Payload, out var doc, out var id, out var rawCreatedAt, out var rawUpdatedAt, out var data, out _)) { return new RawBatchFallback(); }

                using (doc)
                {
                    if (!string.Equals(id, docId, StringComparison.Ordinal)
                        || !OpLogApplier.TryNormalizeTimestamp(rawCreatedAt, out var createdAt)
                        || !OpLogApplier.TryNormalizeTimestamp(rawUpdatedAt, out var updatedAt))
                    {
                        return new RawBatchFallback();
                    }

                    if (DocumentCodec.PrepareForWrite(compiled, id, data, isPartialUpdate: false, existingData: null, timeProvider: null) is not PreparedDocument prepared)
                    {
                        return new RawBatchFallback();
                    }

                    var dictId = compactStorage
                        ? GetOrTrainSingleDictionaryRaw(db, databaseKey, compiled, in prepared, ref stagedDicts, canStage: true)
                        : 0UL;
                    var plan = OpLogApplier.GetUpsertPlan(compiled);
                    if (RawUpsertDocument(db, state, compiled, plan, prepared, createdAt, updatedAt, compactStorage, dictId, out var rowid) is { } uErr) { return MapRawStepOutcome(uErr); }
                    if (compiled.HasSearchableFields && RawSyncFts(db, state, compiled, rowid, docId, prepared) is { } fErr) { return MapRawStepOutcome(fErr); }
                }

                if (RawUpsertDocVersion(db, state, entry.Collection, docId, entry.Hlc, entry.OriginNode) is { } dErr) { return MapRawStepOutcome(dErr); }
                if (RawInsertOpLog(db, state, entry, docId, CompactStorageEnabled, out var localSeq) is { } oErr) { return MapRawStepOutcome(oErr); }

                watermarks.Record(entry.OriginNode, localSeq, entry.Hlc);
                staged.Add((entry, localSeq, false));
                appliedAny = true;
                processedCount++;
                lastSourceSeq = entry.Seq;
            }

            if (RawFlushWatermarks(db, state, watermarks, now) is { } wErr) { return MapRawStepOutcome(wErr); }

            long committedCursorSeq = 0;
            if (!string.IsNullOrEmpty(sourcePeerNode) && lastSourceSeq > 0)
            {
                var cursorOutcome = cursorAdvance == PeerCursorAdvance.WhenContiguous
                    ? RawComputeContiguousCursor(db, state, sourcePeerNode, entries, skipped, processedCount)
                    : (PeerCursorOutcome)lastSourceSeq;
                if (cursorOutcome is not long cursorSeq)
                {
                    return cursorOutcome switch { StorageFailure f => f, long => new RawBatchFallback() };
                }

                if (cursorSeq > 0)
                {
                    if (RawUpsertPeerCursor(db, state, sourcePeerNode, cursorSeq, now) is { } cErr) { return MapRawStepOutcome(cErr); }
                    committedCursorSeq = cursorSeq;
                }
            }

            var commitOutcome = SqliteRaw.CommitRaw(db, state);
            if (commitOutcome is not int) { return MapRawStepOutcome(commitOutcome); }
            committed = true;
            PublishTrainedDictionaries(db, databaseKey, stagedDicts);
            if (committedCursorSeq > 0) { tally.CommittedPeerCursor = Math.Max(tally.CommittedPeerCursor, committedCursorSeq); }
            if (appliedAny) { BumpDatabaseWriteEpoch(databaseKey); }
        }
        finally
        {
            if (!committed)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                DiscardStagedDictionaries(db, databaseKey, stagedDicts);
            }
        }

        if (appliedAny && slot.DisplacedUniquesState == 1) { slot.SetDisplacedUniquesState(0); }
        watermarks.ApplyToHotSlot(slot);
        for (var i = 0; i < staged.Count; i++)
        {
            var (entry, localSeq, duplicate) = staged[i];
            if (duplicate) { tally.Duplicate(entry, new RemoteOpDuplicate(entry.OpId)); }
            else { AppliedRemote(tally, entry, new RemoteOpApplied(entry.OpId, localSeq, entry.Hlc)); }
        }

        RecordStaleIncarnations(databaseKey, tally, null);
        return new RawBatchApplied();
    }

    private static async ValueTask<CleanBatchOutcome> RollbackCleanAsync(SqliteTransaction tx, CleanBatchOutcome outcome)
    {
        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
        return outcome;
    }

    private static CleanBatchOutcome CleanFailureOrFallback(StorageFailure failure) =>
        failure.Kind is StorageContended ? failure : new CleanBatchFallback();

    private static CleanBatchOutcome CleanWriteFailureOrFallback(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new CleanBatchFallback(),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteUniqueViolation => new CleanBatchFallback(),
        SqliteForeignKeyViolation => new CleanBatchFallback(),
        SqliteConstraintViolation => new CleanBatchFallback(),
        SqliteStorageFailure => new CleanBatchFallback(),
    };

    private async ValueTask<CleanBatchOutcome> TryApplyCleanBatchAsync(
        SqliteConnection conn, RemoteBatchTally tally, string databaseKey, IReadOnlyList<OpLogEntry> entries,
        int start, int end, string? sourcePeerNode, PeerCursorAdvance cursorAdvance, IReadOnlyList<OpLogSkip> skipped, CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var tx, out var beginFailure)) { return beginFailure; }

        await using (tx)
        {
            var catalogOutcome = await LoadCatalogAsync(databaseKey, conn, tx, cancellationToken).ConfigureAwait(false);
            if (catalogOutcome is not CompiledSchemaCatalog catalog)
            {
                var outcome = catalogOutcome switch { StorageFailure f => CleanFailureOrFallback(f), CompiledSchemaCatalog => new CleanBatchFallback() };
                return await RollbackCleanAsync(tx, outcome).ConfigureAwait(false);
            }

            var existingOutcome = await OpLogApplier.ReadExistingOpIdsAsync(conn, tx, entries, start, end, cancellationToken).ConfigureAwait(false);
            if (existingOutcome is not HashSet<string> existingOpIds)
            {
                var outcome = existingOutcome switch { StorageFailure f => CleanFailureOrFallback(f), HashSet<string> => new CleanBatchFallback() };
                return await RollbackCleanAsync(tx, outcome).ConfigureAwait(false);
            }

            var buildsSchema = entries[start] is { } opening && BuildsSchema(opening);
            catalog = buildsSchema ? GrowingCatalog(catalog) : catalog;
            var histories = HistoriesFor(databaseKey);
            var watermarks = new WatermarkAccumulator();
            var staged = new List<(OpLogEntry Entry, ApplyRemoteOpOutcome Outcome)>(end - start);
            long lastSourceSeq = 0;
            var processedCount = 0;
            for (var i = start; i < end; i++)
            {
                if (entries[i] is not { } received) { continue; }
                var entry = OpLogApplier.WithPayloadEpoch(received);
                Clock.Observe(entry.Hlc);
                if (buildsSchema && i > start && OpLogApplier.MissingCreateTarget(entry, catalog.Schemas))
                {
                    end = i;
                    break;
                }
                ApplyRemoteOpOutcome outcome = !existingOpIds.Add(entry.OpId)
                    ? new RemoteOpDuplicate(entry.OpId)
                    : await OpLogApplier.StageNewAsync(conn, tx, catalog, entry, histories, now, nodeId, watermarks, cancellationToken, CompactStorageEnabled).ConfigureAwait(false);
                if (outcome is StorageFailure stepFailure) { return await RollbackCleanAsync(tx, CleanFailureOrFallback(stepFailure)).ConfigureAwait(false); }
                if (outcome is not (RemoteOpApplied or RemoteOpSuperseded or RemoteOpDuplicate)) { return await RollbackCleanAsync(tx, new CleanBatchFallback()).ConfigureAwait(false); }
                if (buildsSchema && MovesCollectionEpoch(entry)) { ForgetCollectionEpoch(databaseKey, entry.Collection); }
                if (buildsSchema && outcome is RemoteOpApplied && !await GrowAsync(conn, tx, catalog, entry.Collection, cancellationToken).ConfigureAwait(false)) { return await RollbackCleanAsync(tx, new CleanBatchFallback()).ConfigureAwait(false); }
                staged.Add((entry, outcome));
                processedCount++;
                lastSourceSeq = entry.Seq;
            }

            var wmFlush = await watermarks.FlushAsync(conn, tx, now, cancellationToken).ConfigureAwait(false);
            if (wmFlush is not int) { return await RollbackCleanAsync(tx, CleanWriteFailureOrFallback(wmFlush)).ConfigureAwait(false); }

            long committedCursorSeq = 0;
            if (!string.IsNullOrEmpty(sourcePeerNode) && lastSourceSeq > 0)
            {
                var cursorTarget = cursorAdvance == PeerCursorAdvance.WhenContiguous
                    ? await ContiguousCursorAsync(conn, tx, sourcePeerNode, entries, skipped, processedCount, cancellationToken).ConfigureAwait(false)
                    : (PeerCursorOutcome)lastSourceSeq;
                if (cursorTarget is not long cursorSeq)
                {
                    var outcome = cursorTarget switch { StorageFailure f => CleanFailureOrFallback(f), long => new CleanBatchFallback() };
                    return await RollbackCleanAsync(tx, outcome).ConfigureAwait(false);
                }

                if (cursorSeq > 0)
                {
                    var cursorWrite = await OpLogWriter.UpsertPeerCursorAsync(conn, tx, sourcePeerNode, cursorSeq, now, cancellationToken).ConfigureAwait(false);
                    if (cursorWrite is not int) { return await RollbackCleanAsync(tx, CleanWriteFailureOrFallback(cursorWrite)).ConfigureAwait(false); }
                    committedCursorSeq = cursorSeq;
                }
            }

            var commitOutcome = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            if (commitOutcome is not int) { return await RollbackCleanAsync(tx, CleanWriteFailureOrFallback(commitOutcome)).ConfigureAwait(false); }
            if (committedCursorSeq > 0) { tally.CommittedPeerCursor = Math.Max(tally.CommittedPeerCursor, committedCursorSeq); }
            if (buildsSchema) { RefreshHotSlotForRemoteOp(databaseKey, staged[0].Entry, applied: true, localSeq: 0L); }
            BumpDatabaseWriteEpoch(databaseKey);

            var hotSlot = _hot.Peek(databaseKey);
            var clearedDisplaced = false;

            for (var i = 0; i < staged.Count; i++)
            {
                var (entry, outcome) = staged[i];
                if (outcome is RemoteOpApplied applied)
                {
                    if (hotSlot is not null)
                    {
                        watermarks.Record(entry.OriginNode, applied.LocalSeq, entry.Hlc);
                        if (!clearedDisplaced && hotSlot.DisplacedUniquesState == 1 && entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
                        {
                            hotSlot.SetDisplacedUniquesState(0);
                            clearedDisplaced = true;
                        }
                    }
                    AppliedRemote(tally, entry, applied);
                }
                else if (outcome is RemoteOpSuperseded superseded)
                {
                    RefreshHotSlotForRemoteOp(databaseKey, entry, applied: false, superseded.LocalSeq);
                    tally.Superseded(entry, superseded);
                }
                else if (outcome is RemoteOpDuplicate duplicate)
                {
                    tally.Duplicate(entry, duplicate);
                }
            }

            if (hotSlot is not null) { watermarks.ApplyToHotSlot(hotSlot); }
            RecordStaleIncarnations(databaseKey, tally, null);
            return new CleanBatchApplied(end);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PassesIncarnationFast(OpLogEntry entry, CollectionHistory history) =>
        entry.Epoch is { } written
            ? written == history.EpochDrop && history.EpochlessDrop.CompareTo(written) <= 0
            : history.AnyDrop == CollectionEpoch.None;

    private static RawBatchOutcome MapRawStepOutcome(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new RawBatchFallback(),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteUniqueViolation => new RawBatchFallback(),
        SqliteForeignKeyViolation => new RawBatchFallback(),
        SqliteConstraintViolation => new RawBatchFallback(),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RawStep(RawHandleState state, sqlite3_stmt stmt, nint pStmt) =>
        pStmt != 0 ? (state.HasProgressHandler ? NativeSqlite.Step(pStmt) : NativeSqlite.StepFast(pStmt)) : raw.sqlite3_step(stmt);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RawReset(sqlite3_stmt stmt, nint pStmt) =>
        pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RawBindText(sqlite3_stmt stmt, nint pStmt, int idx, string value)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindText(pStmt, idx, value); }
        else { raw.sqlite3_bind_text(stmt, idx, value); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RawBindInt64(sqlite3_stmt stmt, nint pStmt, int idx, long value)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindInt64(pStmt, idx, value); }
        else { raw.sqlite3_bind_int64(stmt, idx, value); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RawBindNull(sqlite3_stmt stmt, nint pStmt, int idx)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindNull(pStmt, idx); }
        else { raw.sqlite3_bind_null(stmt, idx); }
    }

    private static SqliteWriteOutcome? RawStepDoneExclusive(sqlite3 db, RawHandleState state, string sql, sqlite3_stmt stmt, nint pStmt)
    {
        var rc = RawStep(state, stmt, pStmt);
        if (rc != raw.SQLITE_DONE)
        {
            var err = SqliteRaw.MapError(db, rc);
            SqliteRaw.EvictExclusiveStatement(state, sql);
            return err;
        }
        if (RawReset(stmt, pStmt) != raw.SQLITE_OK) { SqliteRaw.EvictExclusiveStatement(state, sql); }
        return null;
    }

    private static SqliteWriteOutcome? RawOpExists(sqlite3 db, RawHandleState state, string opId, out bool exists)
    {
        exists = false;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, RawOpExistsSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        RawBindText(stmt, pStmt, 1, opId);
        var rc = RawStep(state, stmt, pStmt);
        if (rc == raw.SQLITE_ROW) { exists = true; }
        else if (rc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, RawOpExistsSql); return err; }
        if (RawReset(stmt, pStmt) != raw.SQLITE_OK) { SqliteRaw.EvictExclusiveStatement(state, RawOpExistsSql); }
        return null;
    }

    private static SqliteWriteOutcome? RawCheckIncomingWins(sqlite3 db, RawHandleState state, OpLogEntry entry, string docId, out bool incomingWins)
    {
        incomingWins = true;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, RawDocVersionSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        RawBindText(stmt, pStmt, 1, entry.Collection);
        RawBindText(stmt, pStmt, 2, docId);
        var rc = RawStep(state, stmt, pStmt);
        if (rc == raw.SQLITE_ROW)
        {
            var existingHlc = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, 0) : raw.sqlite3_column_int64(stmt, 0);
            var existingDeleted = (pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, 2) : raw.sqlite3_column_int64(stmt, 2)) != 0;
            if (existingDeleted || entry.Hlc < existingHlc) { incomingWins = false; }
            else if (entry.Hlc == existingHlc)
            {
                var existingOrigin = pStmt != 0
                    ? Encoding.UTF8.GetString(NativeSqlite.ColumnTextSpan(pStmt, 1))
                    : raw.sqlite3_column_text(stmt, 1).utf8_to_string();
                incomingWins = StringComparer.Ordinal.Compare(entry.OriginNode, existingOrigin) > 0;
            }
        }
        else if (rc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, RawDocVersionSql); return err; }
        if (RawReset(stmt, pStmt) != raw.SQLITE_OK) { SqliteRaw.EvictExclusiveStatement(state, RawDocVersionSql); }
        return null;
    }

    private static unsafe SqliteWriteOutcome? RawUpsertDocument(
        sqlite3 db, RawHandleState state, CompiledCollection compiled, CompiledUpsertPlan plan,
        PreparedDocument prepared, string createdAt, string updatedAt, bool compactStorage, ulong dictId, out long rowid)
    {
        rowid = 0;
        var returningRowid = compiled.HasSearchableFields;
        var sql = returningRowid ? plan.PositionalUpsertReturningRowidSql : plan.PositionalUpsertSql;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }

        int rc;
        if (pStmt != 0)
        {
            var rawUtf8 = prepared.GetSourceUtf8Span();
            fixed (byte* pRaw = rawUtf8)
            {
                _ = pRaw;
                _ = NativeSqlite.BindText(pStmt, 1, prepared.Id);
                _ = NativeSqlite.BindText(pStmt, 2, createdAt);
                _ = NativeSqlite.BindText(pStmt, 3, updatedAt);
                BindPreparedColumnsNative(pStmt, compiled, prepared, rawUtf8, startIndex: 4, compactStorage: compactStorage, dictId: dictId);
                rc = state.HasProgressHandler ? NativeSqlite.Step(pStmt) : NativeSqlite.StepFast(pStmt);
                if (returningRowid && rc == raw.SQLITE_ROW)
                {
                    rowid = NativeSqlite.ColumnInt64(pStmt, 0);
                    rc = state.HasProgressHandler ? NativeSqlite.Step(pStmt) : NativeSqlite.StepFast(pStmt);
                }
            }
        }
        else
        {
            raw.sqlite3_bind_text(stmt, 1, prepared.Id);
            raw.sqlite3_bind_text(stmt, 2, createdAt);
            raw.sqlite3_bind_text(stmt, 3, updatedAt);
            BindPreparedColumns(stmt, compiled, prepared, startIndex: 4, compactStorage: compactStorage, dictId: dictId);
            rc = raw.sqlite3_step(stmt);
            if (returningRowid && rc == raw.SQLITE_ROW) { rowid = raw.sqlite3_column_int64(stmt, 0); rc = raw.sqlite3_step(stmt); }
        }

        if (rc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, sql); return err; }
        if (RawReset(stmt, pStmt) != raw.SQLITE_OK) { SqliteRaw.EvictExclusiveStatement(state, sql); }
        return null;
    }

    private static SqliteWriteOutcome? RawSyncFts(sqlite3 db, RawHandleState state, CompiledCollection compiled, long rowid, string docId, PreparedDocument prepared)
    {
        var hasUtf8 = prepared.SearchTextUtf8Length > 0 && prepared.SearchTextUtf8 is not null;
        var text = hasUtf8 ? string.Empty : prepared.SearchText;
        if (compiled.IsContentlessFts)
        {
            var contentlessDelSql = compiled.FtsDeletePositionalSql;
            if (SqliteRaw.BorrowExclusiveStatement(db, state, contentlessDelSql, out var cDelStmt, out var pcDel, skipClearBindings: true) is { } cDelPrepErr) { return cDelPrepErr; }
            RawBindInt64(cDelStmt, pcDel, 1, rowid);
            if (RawStepDoneExclusive(db, state, contentlessDelSql, cDelStmt, pcDel) is { } cDelErr) { return cDelErr; }
            if (!hasUtf8 && text.Length == 0) { return null; }

            var insertSql = compiled.FtsInsertPositionalSql;
            if (SqliteRaw.BorrowExclusiveStatement(db, state, insertSql, out var cInsStmt, out var pcIns, skipClearBindings: true) is { } cInsPrepErr) { return cInsPrepErr; }
            RawBindInt64(cInsStmt, pcIns, 1, rowid);
            if (hasUtf8)
            {
                var span = prepared.SearchTextUtf8.AsSpan(0, prepared.SearchTextUtf8Length);
                if (pcIns != 0) { _ = NativeSqlite.BindUtf8(pcIns, 2, span); }
                else { SqliteRaw.BindUtf8(cInsStmt, 2, span); }
            }
            else { RawBindText(cInsStmt, pcIns, 2, text); }
            return RawStepDoneExclusive(db, state, insertSql, cInsStmt, pcIns);
        }

        if (!hasUtf8 && text.Length == 0)
        {
            var delSql = compiled.FtsDeletePositionalSql;
            if (SqliteRaw.BorrowExclusiveStatement(db, state, delSql, out var delStmt, out var pDel, skipClearBindings: true) is { } delPrepErr) { return delPrepErr; }
            RawBindInt64(delStmt, pDel, 1, rowid);
            return RawStepDoneExclusive(db, state, delSql, delStmt, pDel);
        }

        var upsertSql = compiled.FtsUpsertPositionalSql;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, upsertSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        RawBindInt64(stmt, pStmt, 1, rowid);
        RawBindText(stmt, pStmt, 2, docId);
        if (hasUtf8)
        {
            var span = prepared.SearchTextUtf8.AsSpan(0, prepared.SearchTextUtf8Length);
            if (pStmt != 0) { _ = NativeSqlite.BindUtf8(pStmt, 3, span); }
            else { SqliteRaw.BindUtf8(stmt, 3, span); }
        }
        else { RawBindText(stmt, pStmt, 3, text); }
        return RawStepDoneExclusive(db, state, upsertSql, stmt, pStmt);
    }

    private static SqliteWriteOutcome? RawUpsertDocVersion(sqlite3 db, RawHandleState state, string collection, string docId, long hlc, string originNode)
    {
        var pDv = SqliteRaw.BorrowOpLogPtr(db, state, OpLogStmtSlot.UpsertDocVersion, RawUpsertDocVersionSql, out var dvStmt, out var prepErr);
        if (prepErr is not null) { return prepErr; }
        RawBindText(dvStmt!, pDv, 1, collection);
        RawBindText(dvStmt!, pDv, 2, docId);
        RawBindInt64(dvStmt!, pDv, 3, hlc);
        RawBindText(dvStmt!, pDv, 4, originNode);
        RawBindInt64(dvStmt!, pDv, 5, 0L);
        var rc = RawStep(state, dvStmt!, pDv);
        if (rc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, rc); SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.UpsertDocVersion); return err; }
        if (RawReset(dvStmt!, pDv) != raw.SQLITE_OK) { SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.UpsertDocVersion); }
        return null;
    }

    private static SqliteWriteOutcome? RawInsertOpLog(sqlite3 db, RawHandleState state, OpLogEntry entry, string docId, bool compressPayload, out long localSeq)
    {
        localSeq = 0;
        var pOpLog = SqliteRaw.BorrowOpLogPtr(db, state, OpLogStmtSlot.InsertOpLog, RawInsertOpLogSql, out var opStmt, out var prepErr);
        if (prepErr is not null) { return prepErr; }
        RawBindText(opStmt!, pOpLog, 1, entry.OpId);
        RawBindText(opStmt!, pOpLog, 2, entry.OriginNode);
        RawBindInt64(opStmt!, pOpLog, 3, entry.Hlc);
        RawBindText(opStmt!, pOpLog, 4, entry.Kind);
        RawBindText(opStmt!, pOpLog, 5, entry.Collection);
        RawBindText(opStmt!, pOpLog, 6, docId);
        var payloadObj = OpLogWriter.TryCompressPayloadObject(entry.Kind, entry.Payload, compressPayload);
        if (payloadObj is byte[] blob)
        {
            if (pOpLog != 0) { _ = NativeSqlite.BindBlob(pOpLog, 7, blob); }
            else { raw.sqlite3_bind_blob(opStmt!, 7, blob); }
        }
        else
        {
            RawBindText(opStmt!, pOpLog, 7, entry.Payload);
        }
        RawBindText(opStmt!, pOpLog, 8, entry.CreatedAt);
        if (entry.Epoch is { } ep) { RawBindInt64(opStmt!, pOpLog, 9, ep.Hlc); RawBindText(opStmt!, pOpLog, 10, ep.OriginNode); }
        else { RawBindNull(opStmt!, pOpLog, 9); RawBindNull(opStmt!, pOpLog, 10); }
        var rc = RawStep(state, opStmt!, pOpLog);
        if (rc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, rc); SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.InsertOpLog); return err; }
        localSeq = state.DbPtr != 0 ? NativeSqlite.LastInsertRowid(state.DbPtr) : raw.sqlite3_last_insert_rowid(db);
        if (RawReset(opStmt!, pOpLog) != raw.SQLITE_OK) { SqliteRaw.EvictOpLogSlot(state, OpLogStmtSlot.InsertOpLog); }
        return null;
    }

    private static SqliteWriteOutcome? RawFlushWatermarks(sqlite3 db, RawHandleState state, WatermarkAccumulator watermarks, string now)
    {
        if (watermarks.FirstOrigin is not { } firstOrigin) { return null; }
        if (RawUpsertWatermark(db, state, firstOrigin, watermarks.FirstMaxSeq, watermarks.FirstMaxHlc, now) is { } firstErr) { return firstErr; }
        if (watermarks.Others is not { } others) { return null; }
        foreach (var (origin, (maxSeq, maxHlc)) in others)
        {
            if (RawUpsertWatermark(db, state, origin, maxSeq, maxHlc, now) is { } err) { return err; }
        }
        return null;
    }

    private static SqliteWriteOutcome? RawUpsertWatermark(sqlite3 db, RawHandleState state, string origin, long maxSeq, long maxHlc, string now)
    {
        if (SqliteRaw.BorrowExclusiveStatement(db, state, RawUpsertWatermarkSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        RawBindText(stmt, pStmt, 1, origin);
        RawBindInt64(stmt, pStmt, 2, maxSeq);
        RawBindInt64(stmt, pStmt, 3, maxHlc);
        RawBindText(stmt, pStmt, 4, now);
        return RawStepDoneExclusive(db, state, RawUpsertWatermarkSql, stmt, pStmt);
    }

    private static PeerCursorOutcome RawComputeContiguousCursor(
        sqlite3 db, RawHandleState state, string sourcePeerNode, IReadOnlyList<OpLogEntry> entries, IReadOnlyList<OpLogSkip> skipped, int processedCount)
    {
        if (RawReadPeerCursor(db, state, sourcePeerNode, out var cursor) is { } readErr)
        {
            return readErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(readErr));
        }

        if (skipped.Count == 0)
        {
            var next = cursor;
            var sequential = true;
            var seen = 0;
            for (var i = 0; i < entries.Count && seen < processedCount; i++)
            {
                if (entries[i] is not { } entry) { continue; }
                seen++;
                if (entry.Seq == next + 1) { next++; }
                else if (entry.Seq > cursor) { sequential = false; break; }
            }
            if (sequential) { return next > cursor ? next : 0L; }
        }

        var covered = new HashSet<long>();
        var entrySeqs = new HashSet<long>();
        var seenOpIds = new HashSet<string>(StringComparer.Ordinal);
        long maxProcessedSeq = 0;
        var seenProcessed = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not { } entry) { continue; }
            entrySeqs.Add(entry.Seq);
            if (!string.IsNullOrEmpty(entry.OpId)) { seenOpIds.Add(entry.OpId); }
            if (seenProcessed < processedCount)
            {
                seenProcessed++;
                if (entry.Seq > maxProcessedSeq) { maxProcessedSeq = entry.Seq; }
                if (entry.Seq > cursor) { covered.Add(entry.Seq); }
            }
        }

        if (skipped.Count == 0) { return ExtendContiguous(cursor, covered, Array.Empty<OpLogSkip>()); }

        var limit = Math.Min(skipped.Count, MaxAcceptedSkips);
        for (var i = 0; i < limit; i++)
        {
            var skip = skipped[i];
            if (skip is null || skip.Seq <= cursor || skip.Seq >= maxProcessedSeq || entrySeqs.Contains(skip.Seq) || string.IsNullOrEmpty(skip.OpId) || !seenOpIds.Add(skip.OpId))
            {
                continue;
            }
            if (RawCheckForeignSkip(db, state, skip.OpId, sourcePeerNode, out var present) is { } checkErr)
            {
                return checkErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(checkErr));
            }
            if (present) { covered.Add(skip.Seq); }
        }

        return ExtendContiguous(cursor, covered, Array.Empty<OpLogSkip>());
    }

    private static SqliteWriteOutcome? RawReadPeerCursor(sqlite3 db, RawHandleState state, string peerNode, out long cursor)
    {
        cursor = 0;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, RawSelectPeerCursorSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        RawBindText(stmt, pStmt, 1, peerNode);
        var rc = RawStep(state, stmt, pStmt);
        if (rc == raw.SQLITE_ROW) { cursor = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, 0) : raw.sqlite3_column_int64(stmt, 0); }
        else if (rc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, RawSelectPeerCursorSql); return err; }
        if (RawReset(stmt, pStmt) != raw.SQLITE_OK) { SqliteRaw.EvictExclusiveStatement(state, RawSelectPeerCursorSql); }
        return null;
    }

    private static SqliteWriteOutcome? RawCheckForeignSkip(sqlite3 db, RawHandleState state, string opId, string sourcePeerNode, out bool present)
    {
        present = false;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, RawCheckForeignSkipSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        RawBindText(stmt, pStmt, 1, opId);
        RawBindText(stmt, pStmt, 2, sourcePeerNode);
        var rc = RawStep(state, stmt, pStmt);
        if (rc == raw.SQLITE_ROW) { present = true; }
        else if (rc != raw.SQLITE_DONE) { var err = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, RawCheckForeignSkipSql); return err; }
        if (RawReset(stmt, pStmt) != raw.SQLITE_OK) { SqliteRaw.EvictExclusiveStatement(state, RawCheckForeignSkipSql); }
        return null;
    }

    private static SqliteWriteOutcome? RawUpsertPeerCursor(sqlite3 db, RawHandleState state, string peerNode, long lastSeq, string now)
    {
        if (SqliteRaw.BorrowExclusiveStatement(db, state, RawUpsertPeerCursorSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        RawBindText(stmt, pStmt, 1, peerNode);
        RawBindInt64(stmt, pStmt, 2, lastSeq);
        RawBindText(stmt, pStmt, 3, now);
        return RawStepDoneExclusive(db, state, RawUpsertPeerCursorSql, stmt, pStmt);
    }
}
