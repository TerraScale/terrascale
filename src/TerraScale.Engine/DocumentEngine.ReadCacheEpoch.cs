using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
    private static readonly ConditionalWeakTable<CompiledCollection, ConcurrentDictionary<ulong, DirectUpdatePlan>> ConditionalDirectUpdatePlanByCollection = new();
    private static readonly ConcurrentDictionary<string, DirectUpdatePlan> ConditionalDirectUpdatePlanFallback = new(StringComparer.Ordinal);

    public bool TryGetHotWriteEpoch(string databaseKey, out long epoch) =>
        _hot.TryGetHotWriteEpoch(databaseKey, out epoch);

    public long GetDatabaseWriteEpoch(string databaseKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        return _hot.GetWriteEpoch(databaseKey);
    }

    public void BumpDatabaseWriteEpoch(string databaseKey)
    {
        if (string.IsNullOrEmpty(databaseKey))
        {
            return;
        }

        _hot.BumpWriteEpoch(databaseKey);
    }

    private bool TryConditionalUpdateRawFast(
        string databaseKey, string collectionName, string id, JsonElement payload, ExpectedVersionOutcome? expected,
        CancellationToken cancellationToken, out ConditionalWriteOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        {
            slot.ExitReader(); outcome = default; return false;
        }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false; outcome = default;
        try
        {
            try { succeeded = TryConditionalUpdateRawWithSlot(slot, databaseKey, collectionName, id, payload, expected, ref deferredCommits, cancellationToken, out outcome); }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryConditionalUpdateRawWithSlot(
        DbLeaseSlot slot, string databaseKey, string collectionName, string id, JsonElement payload, ExpectedVersionOutcome? expected,
        ref DeferredCommitBuffer deferredCommits, CancellationToken cancellationToken, out ConditionalWriteOutcome outcome)
    {
        if (slot.Catalog is not { } catalog) { outcome = default; return false; }
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { outcome = new CollectionNotFound(collectionName); return true; }
        if (compiled.Schema.Mode == CollectionMode.Schemaless
            || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1)
            || CheckPayloadText(payload) is not null
            || !TryCompileFastDirectPatch(compiled, payload, out var fastPatch))
        {
            outcome = default; return false;
        }

        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentLocalRawWriter(slot, databaseKey, out var writer)) { outcome = default; return false; }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }
            var committed = false;
            try
            {
                var utcNow = NextWriteTimestamp(databaseKey, db);
                var nowMs = utcNow.ToUnixTimeMilliseconds();
                Span<byte> nowBuf = stackalloc byte[28];
                var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];

                StoredDocument? doc;
                byte[]? snapshotUtf8;
                int dataBytes;
                if (expected is DateTimeOffset want)
                {
                    Span<byte> wantBuf = stackalloc byte[28];
                    var wantUtf8 = wantBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(want, wantBuf)];
                    if (ExecuteDirectPartialTypedUpdateConditional(db, state, compiled, id, ref fastPatch, utcNow, nowUtf8, wantUtf8, out doc, out snapshotUtf8, out dataBytes, cancellationToken) is { } err)
                    {
                        outcome = WidenWriteOutcome(err); return true;
                    }
                    if (doc is null)
                    {
                        var fetched = FetchVersionAndRowidRaw(db, state, compiled, id, cancellationToken);
                        if (fetched is not VersionAndRowid current)
                        {
                            outcome = fetched switch { DocumentNotFound dnf => dnf, StorageFailure f => f, VersionAndRowid => new StorageFailure("Precondition check ended in an inconsistent state.") };
                            return true;
                        }
                        ObserveWriteTimestamp(databaseKey, current.UpdatedAt);
                        if (!MatchesUpdatedAt(current.UpdatedAt, want)) { outcome = new PreconditionFailed(compiled.Schema.Name, id, current.UpdatedAt); return true; }
                        var fallback = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, ref fastPatch, utcNow, nowUtf8, out snapshotUtf8, out dataBytes, cancellationToken);
                        if (fallback is not StoredDocument updatedDoc) { outcome = WidenWriteOutcome(fallback); return true; }
                        doc = updatedDoc;
                    }
                }
                else
                {
                    var direct = ExecuteDirectPartialTypedUpdate(db, state, compiled, id, ref fastPatch, utcNow, nowUtf8, out snapshotUtf8, out dataBytes, cancellationToken);
                    if (direct is not StoredDocument updatedDoc) { outcome = WidenWriteOutcome(direct); return true; }
                    doc = updatedDoc;
                }

                ObserveWriteTimestamp(databaseKey, doc.UpdatedAt);
                var opOutcome = BuildPendingWriteOp(OpLogKinds.DocumentUpdate, compiled.Schema.Name, doc, snapshotUtf8, dataBytes, nowUtf8);
                if (opOutcome is not PendingOp pendingOp)
                {
                    outcome = opOutcome switch { EngineValidationFailure tooLarge => tooLarge, PendingOp => new StorageFailure("Unexpected write op state.") };
                    return true;
                }
                var commit = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, hasEpoch ? cachedEpoch : CollectionEpoch.None, nowMs, nowUtf8, compiled.NameUtf8, ref deferredCommits, out _, out _, cancellationToken);
                if (commit is int) { committed = true; outcome = doc; return true; }
                outcome = WidenWriteOutcome(MapWriteError(commit));
                return true;
            }
            finally { if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
        }
    }

    private bool TryConditionalDeleteRawFast(
        string databaseKey, string collectionName, string id, ExpectedVersionOutcome? expected,
        CancellationToken cancellationToken, out ConditionalDeleteOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        {
            slot.ExitReader(); outcome = default; return false;
        }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false; outcome = default;
        try
        {
            try { succeeded = TryConditionalDeleteRawWithSlot(slot, databaseKey, collectionName, id, expected, ref deferredCommits, cancellationToken, out outcome); }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryConditionalDeleteRawWithSlot(
        DbLeaseSlot slot, string databaseKey, string collectionName, string id, ExpectedVersionOutcome? expected,
        ref DeferredCommitBuffer deferredCommits, CancellationToken cancellationToken, out ConditionalDeleteOutcome outcome)
    {
        if (slot.Catalog is not { } catalog) { outcome = default; return false; }
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { outcome = new CollectionNotFound(collectionName); return true; }
        if (compiled.HasDeleteChildren || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1)) { outcome = default; return false; }

        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentLocalRawWriter(slot, databaseKey, out var writer)) { outcome = default; return false; }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }
            var committed = false;
            try
            {
                var fetched = FetchVersionAndRowidRaw(db, state, compiled, id, cancellationToken);
                if (fetched is not VersionAndRowid versionRow)
                {
                    outcome = fetched switch { DocumentNotFound dnf => dnf, StorageFailure f => f, VersionAndRowid => new StorageFailure("Precondition check ended in an inconsistent state.") };
                    return true;
                }
                ObserveWriteTimestamp(databaseKey, versionRow.UpdatedAt);
                if (expected is DateTimeOffset want && !MatchesUpdatedAt(versionRow.UpdatedAt, want))
                {
                    outcome = new PreconditionFailed(compiled.Schema.Name, id, versionRow.UpdatedAt); return true;
                }

                var deleted = ExecuteSingleDeleteRaw(db, state, compiled, id, knownRowid: versionRow.Rowid, cancellationToken);
                if (deleted is not DocumentDeleted done)
                {
                    outcome = deleted switch { CollectionNotFound nf => nf, DocumentNotFound dnf => dnf, ForeignKeyFailure fk => fk, StorageFailure f => f, DocumentDeleted d => d };
                    return true;
                }

                var utcNow = NextWriteTimestamp(databaseKey, db);
                var nowMs = utcNow.ToUnixTimeMilliseconds();
                Span<byte> nowBuf = stackalloc byte[28];
                var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                var pendingOp = DocumentDeleteOp(compiled.Schema.Name, done, Clock.Next());
                var commit = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, hasEpoch ? cachedEpoch : CollectionEpoch.None, nowMs, nowUtf8, compiled.NameUtf8, ref deferredCommits, out _, out _, cancellationToken);
                if (commit is int) { committed = true; outcome = done; return true; }
                outcome = MapDeleteError(commit) switch { CollectionNotFound nf => nf, DocumentNotFound dnf => dnf, ForeignKeyFailure fk => fk, StorageFailure f => f, DocumentDeleted d => d };
                return true;
            }
            finally { if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
        }
    }

    private static ConditionalWriteOutcome WidenWriteOutcome(WriteDocumentOutcome outcome) => outcome switch
    {
        StoredDocument doc => doc,
        CollectionNotFound nf => nf,
        DocumentNotFound dnf => dnf,
        EngineValidationFailure v => v,
        UniqueConstraintFailure u => u,
        ForeignKeyFailure fk => fk,
        StorageFailure f => f,
    };

    private static DirectUpdatePlan GetOrBuildConditionalDirectUpdatePlan(CompiledCollection compiled, ref FastTypedPatch fastPatch)
    {
        ulong packed = 0;
        var canPack = true;
        for (var i = 0; i < fastPatch.Count; i++)
        {
            var fIdx = fastPatch.Columns[i].FieldIndex;
            if ((uint)fIdx >= 255u) { canPack = false; break; }
            packed = (packed << 8) | (uint)(fIdx + 1);
        }
        if (canPack)
        {
            var perCollection = ConditionalDirectUpdatePlanByCollection.GetOrCreateValue(compiled);
            if (!perCollection.TryGetValue(packed, out var cached))
            {
                cached = BuildDirectUpdatePlan(compiled, ref fastPatch, conditional: true);
                if (perCollection.Count < MaxCachedDirectUpdateSql) { perCollection.TryAdd(packed, cached); }
            }
            return cached;
        }
        var keySb = new StringBuilder(compiled.QuotedTable.Length + compiled.ReturningColumns.Length + (fastPatch.Count * 16));
        keySb.Append(compiled.QuotedTable).Append('\0').Append(compiled.ReturningColumns);
        for (var i = 0; i < fastPatch.Count; i++) { keySb.Append('\0').Append(compiled.QuotedFieldColumns[fastPatch.Columns[i].FieldIndex]); }
        var key = keySb.ToString();
        if (ConditionalDirectUpdatePlanFallback.TryGetValue(key, out var fallbackCached)) { return fallbackCached; }
        var fallbackBuilt = BuildDirectUpdatePlan(compiled, ref fastPatch, conditional: true);
        if (ConditionalDirectUpdatePlanFallback.Count < MaxCachedDirectUpdateSql) { ConditionalDirectUpdatePlanFallback.TryAdd(key, fallbackBuilt); }
        return fallbackBuilt;
    }

    private static unsafe WriteDocumentOutcome? ExecuteDirectPartialTypedUpdateConditional(
        sqlite3 db, RawHandleState state, CompiledCollection compiled, string id,
        ref FastTypedPatch patch, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8, ReadOnlySpan<byte> expectedUtf8,
        out StoredDocument? stored, out byte[]? snapshotUtf8, out int dataBytes, CancellationToken cancellationToken)
    {
        stored = null; snapshotUtf8 = null; dataBytes = 0;
        cancellationToken.ThrowIfCancellationRequested();
        var plan = GetOrBuildConditionalDirectUpdatePlan(compiled, ref patch);
        var rawUtf8 = patch.GetSourceUtf8Span();
        if (SqliteRaw.BorrowExclusiveStatement(db, state, plan.Sql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return MapWriteError(prepErr); }
        var healthy = false;
        try
        {
            if (pStmt != 0)
            {
                Span<byte> idBuf = stackalloc byte[128];
                var useFastStep = !state.HasProgressHandler;
                fixed (byte* pRaw = rawUtf8)
                fixed (byte* pNow = nowUtf8)
                fixed (byte* pExp = expectedUtf8)
                {
                    _ = pRaw; _ = pNow; _ = pExp;
                    if (id.Length <= 128 && Ascii.FromUtf16(id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 1, idBuf[..idLen]); }
                    else { NativeSqlite.BindText(pStmt, 1, id); }
                    NativeSqlite.BindUtf8Static(pStmt, 2, nowUtf8);
                    NativeSqlite.BindUtf8Static(pStmt, 3, expectedUtf8);
                    for (var i = 0; i < patch.Count; i++) { var tv = patch.Columns[i].Value; BindTypedValueNative(pStmt, i + 4, in tv, rawUtf8); }
                    var rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                    if (rc == raw.SQLITE_ROW)
                    {
                        stored = ReadNarrowUpdatedRow(compiled, plan, ref patch, rawUtf8, id, utcNow, nowUtf8, stmt, pStmt, out snapshotUtf8, out dataBytes);
                        var doneRc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                        if (doneRc != raw.SQLITE_DONE) { return MapWriteError(SqliteRaw.MapError(db, doneRc)); }
                    }
                    else if (rc != raw.SQLITE_DONE) { return MapWriteError(SqliteRaw.MapError(db, rc)); }
                }
                healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                return null;
            }
            raw.sqlite3_bind_text(stmt, 1, id);
            SqliteRaw.BindUtf8(stmt, 2, nowUtf8);
            SqliteRaw.BindUtf8(stmt, 3, expectedUtf8);
            for (var i = 0; i < patch.Count; i++) { var tv = patch.Columns[i].Value; BindTypedValue(stmt, i + 4, in tv, rawUtf8); }
            var fallbackRc = raw.sqlite3_step(stmt);
            if (fallbackRc == raw.SQLITE_ROW)
            {
                stored = ReadNarrowUpdatedRow(compiled, plan, ref patch, rawUtf8, id, utcNow, nowUtf8, stmt, 0, out snapshotUtf8, out dataBytes);
                var doneRc = raw.sqlite3_step(stmt);
                if (doneRc != raw.SQLITE_DONE) { return MapWriteError(SqliteRaw.MapError(db, doneRc)); }
            }
            else if (fallbackRc != raw.SQLITE_DONE) { return MapWriteError(SqliteRaw.MapError(db, fallbackRc)); }
            healthy = raw.sqlite3_reset(stmt) == raw.SQLITE_OK;
            return null;
        }
        finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, plan.Sql); } }
    }
}
