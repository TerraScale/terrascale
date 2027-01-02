using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private ValueTask<TransactionOutcome> InsertBatchUtf8CoreAsync(
        string databaseKey, string collectionName, IReadOnlyList<ReadOnlyMemory<byte>> payloadsUtf8, TransactionTrace? trace, CancellationToken cancellationToken = default)
    {
        if (payloadsUtf8 is null || payloadsUtf8.Count == 0) { return ValueTask.FromResult<TransactionOutcome>(new EngineValidationFailure("Transaction must contain at least one operation.")); }
        if (payloadsUtf8.Count > MaxTransactionOperations) { return ValueTask.FromResult<TransactionOutcome>(new EngineValidationFailure($"Transaction cannot contain more than {MaxTransactionOperations} operations.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<TransactionOutcome>(cancellationToken); }
        return TryInsertBatchUtf8Fast(databaseKey, collectionName, payloadsUtf8, trace, cancellationToken, out var fastOutcome)
            ? ValueTask.FromResult(fastOutcome) : InsertBatchUtf8FallbackAsync(databaseKey, collectionName, payloadsUtf8, trace, cancellationToken);
    }

    private async ValueTask<TransactionOutcome> InsertBatchUtf8FallbackAsync(
        string databaseKey, string collectionName, IReadOnlyList<ReadOnlyMemory<byte>> payloadsUtf8, TransactionTrace? trace, CancellationToken cancellationToken)
    {
        var deferredCommits = default(DeferredCommitBuffer);
        TransactionOutcome? rawOutcome = null;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested && _hot.TryEnterReader(databaseKey) is { } slot)
            {
                try
                {
                    if (TryExecuteBatchUtf8WithSlot(slot, databaseKey, collectionName, payloadsUtf8, trace, ref deferredCommits, cancellationToken, out var outcome))
                    {
                        rawOutcome = outcome;
                    }
                }
                finally { slot.ExitReader(); }
            }
        }
        FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
        if (rawOutcome is { } done) { return done; }

        var count = payloadsUtf8.Count;
        var docs = new JsonDocument[count];
        var ops = new TransactionOperation[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                try { docs[i] = JsonDocument.Parse(payloadsUtf8[i]); }
                catch (JsonException ex) { return FailedInRun(trace, i, new EngineValidationFailure($"Invalid JSON payload at index {i}: {ex.Message}")); }
                ops[i] = new TransactionOperation(TransactionOpKind.Create, collectionName, Data: docs[i].RootElement);
            }
            return await ExecuteTransactionCoreAsync(databaseKey, new TransactionRequest(ops), trace, cancellationToken).ConfigureAwait(false);
        }
        finally { for (var i = 0; i < count; i++) { docs[i]?.Dispose(); } }
    }

    private bool TryInsertBatchUtf8Fast(
        string databaseKey, string collectionName, IReadOnlyList<ReadOnlyMemory<byte>> payloadsUtf8, TransactionTrace? trace, CancellationToken cancellationToken, out TransactionOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        { slot.ExitReader(); outcome = default; return false; }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false;
        outcome = default;
        try
        {
            try { succeeded = TryExecuteBatchUtf8WithSlot(slot, databaseKey, collectionName, payloadsUtf8, trace, ref deferredCommits, cancellationToken, out outcome); }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryExecuteBatchUtf8WithSlot(
        DbLeaseSlot slot, string databaseKey, string collectionName, IReadOnlyList<ReadOnlyMemory<byte>> payloadsUtf8,
        TransactionTrace? trace, ref DeferredCommitBuffer deferredCommits, CancellationToken cancellationToken, out TransactionOutcome outcome)
    {
        if (slot.Catalog is { } fastCatalog)
        {
            if (!fastCatalog.TryGetCollection(collectionName, out var compiled)) { outcome = new CollectionNotFound(collectionName); return true; }
            var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
            var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
            if (compiled.Schema.Mode != CollectionMode.Schemaless && (hasEpoch || !opLogEnabled) && TryRentLocalRawWriter(slot, databaseKey, out var writer))
            {
                using (writer)
                {
                    var count = payloadsUtf8.Count;
                    var db = writer.Handle; var state = writer.State;
                    var utcNow = NextWriteTimestamp(databaseKey, db);
                    var nowMs = utcNow.ToUnixTimeMilliseconds();
                    var preparedBatch = new PreparedDocument[count];
                    for (var k = 0; k < count; k++)
                    {
                        if (!DocumentCodec.TryPrepareTypedInsertUtf8(compiled, null, payloadsUtf8[k], timeProvider, out var prepOut, unixTimeMs: nowMs)) { outcome = default; return false; }
                        if (prepOut is DocumentValidationError invalid) { outcome = FailedInRun(trace, k, new EngineValidationFailure(invalid.Message)); return true; }
                        preparedBatch[k] = prepOut is PreparedDocument ready ? ready : default;
                    }

                    if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }

                    trace?.StartClock();
                    trace?.ReachRun(0);
                    var results = new TransactionResults(count, true);
                    var pendingOps = new List<PendingOp>(count);
                    Span<byte> nowBuf = stackalloc byte[28];
                    var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                    var committed = false;
                    List<(string Collection, ulong DictId)>? stagedDicts = null;
                    try
                    {
                        if (ExecutePreparedBulkCreateRaw(db, state, databaseKey, compiled, preparedBatch, count, results, pendingOps, utcNow, nowUtf8, trace, ref stagedDicts, canStageDict: true, cancellationToken) is { } failedBatch)
                        { outcome = failedBatch; return true; }

                        trace?.Leave();
                        var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                        var commitOutcome = CommitBatchWriteRaw(db, state, slot, databaseKey, pendingOps, epoch, null, nowMs, nowUtf8, compiled.NameUtf8, ref deferredCommits, out _, out _, cancellationToken);
                        if (commitOutcome is int) { committed = true; PublishTrainedDictionaries(db, databaseKey, stagedDicts); outcome = new TransactionResponse(results.Items); return true; }
                        outcome = MapBulkCreateFailure(commitOutcome); return true;
                    }
                    finally { if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); DiscardStagedDictionaries(db, databaseKey, stagedDicts); } }
                }
            }
        }
        outcome = default; return false;
    }

    private bool TryExecuteTransactionFast(string databaseKey, TransactionRequest request, TransactionTrace? trace, CancellationToken cancellationToken, out TransactionOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        { slot.ExitReader(); outcome = default; return false; }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false;
        outcome = default;
        try
        {
            try
            {
                if (slot.Catalog is { } fastCatalog && TryRentLocalRawWriter(slot, databaseKey, out var writer))
                {
                    using (writer)
                    {
                        succeeded = TryExecuteTransactionFastRaw(writer.Handle, writer.State, slot, databaseKey, request, fastCatalog, trace, ref deferredCommits, cancellationToken, out outcome);
                    }
                }
            }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryExecuteTransactionGatedRaw(
        string databaseKey, TransactionRequest request, GateLease lease, TransactionTrace? trace, CancellationToken cancellationToken, out TransactionOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false;
        outcome = default;
        try
        {
            try
            {
                if (slot.Catalog is { } fastCatalog && TryRentLocalRawWriter(slot, databaseKey, out var writer))
                {
                    using (writer)
                    {
                        succeeded = TryExecuteTransactionFastRaw(writer.Handle, writer.State, slot, databaseKey, request, fastCatalog, trace, ref deferredCommits, cancellationToken, out outcome);
                    }
                }
            }
            finally { slot.ExitReader(); if (succeeded) { lease.Dispose(); } }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryExecuteTransactionFastRaw(
        sqlite3 db, RawHandleState? state, DbLeaseSlot slot, string databaseKey,
        TransactionRequest request, CompiledSchemaCatalog catalog, TransactionTrace? trace, ref DeferredCommitBuffer deferredCommits, CancellationToken cancellationToken, out TransactionOutcome outcome)
    {
        var operations = request.Operations;
        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        string? firstCollection = null; CompiledCollection? firstCompiled = null;
        var singleCollection = true; var singleEpoch = CollectionEpoch.None; CollectionEpoch[]? epochs = null;
        FastTypedPatch[]? compiledPatches = null;

        var writes = 0;
        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            if (op is null || op.Collection is null) { outcome = default; return false; }
            if (op.Op == TransactionOpKind.Check)
            {
                if (trace?.Guards is null) { outcome = default; return false; }
                continue;
            }

            CompiledCollection col;
            if (firstCompiled is not null && (ReferenceEquals(op.Collection, firstCollection) || string.Equals(op.Collection, firstCollection, StringComparison.Ordinal))) { col = firstCompiled; }
            else
            {
                if (!catalog.TryGetCollection(op.Collection, out col!)) { outcome = default; return false; }
                if (firstCollection is null)
                {
                    firstCollection = op.Collection; firstCompiled = col;
                    if (TryGetCachedLocalEpoch(slot, databaseKey, firstCollection, out var ep)) { singleEpoch = ep; }
                    else if (opLogEnabled) { outcome = default; return false; }
                }
                else if (singleCollection)
                {
                    singleCollection = false;
                    if (opLogEnabled) { epochs = new CollectionEpoch[operations.Count]; Array.Fill(epochs, singleEpoch, 0, writes); }
                }
            }

            if (op.Op == TransactionOpKind.Update)
            {
                if (op.Id is not { } uid || op.Data is not { } udata || !Identifiers.IsValidDocumentId(uid)
                    || col.Schema.Mode == CollectionMode.Schemaless || (col.HasUniqueGroups && slot.DisplacedUniquesState != 1)
                    || CheckPayloadText(udata) is not null || !TryCompileFastDirectPatch(col, udata, out var compiledPatch))
                { outcome = default; return false; }
                (compiledPatches ??= new FastTypedPatch[operations.Count])[i] = compiledPatch;
            }
            else if (op.Op == TransactionOpKind.Upsert)
            {
                if (state is null || op.Id is not { } id || !Identifiers.IsValidDocumentId(id) || op.Data is null
                    || col.Schema.Mode == CollectionMode.Schemaless || (col.HasUniqueGroups && slot.DisplacedUniquesState != 1))
                { outcome = default; return false; }
            }
            else if (op.Op != TransactionOpKind.Create) { outcome = default; return false; }

            if (!singleCollection && opLogEnabled)
            {
                if (ReferenceEquals(col, firstCompiled)) { epochs![writes] = singleEpoch; }
                else if (!TryGetCachedLocalEpoch(slot, databaseKey, op.Collection, out epochs![writes])) { outcome = default; return false; }
            }
            writes++;
        }
        if (writes == 0) { outcome = default; return false; }

        var runs = PrepareCreateRuns(catalog, operations);
        if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }

        trace?.StartClock();
        var results = new TransactionResults(operations.Count, request.ReturnDocuments);
        var pendingOps = new List<PendingOp>(operations.Count);
        DateTimeOffset utcNow = default;
        long nowMs = 0;
        Span<byte> nowBuf = stackalloc byte[28];
        var nowLen = 0;
        var committed = false;
        List<(string Collection, ulong DictId)>? stagedDicts = null;

        try
        {
            if (trace?.ExpectedVersions is { } expected && (state is null || !MatchesVersionsRaw(db, state, operations, expected)))
            {
                outcome = default;
                return false;
            }

            if (trace?.Guards is { } guards && CheckGuardsRaw(db, state, databaseKey, operations, catalog, guards, trace, cancellationToken) is { } unmet) { outcome = unmet; return true; }

            for (var i = 0; i < operations.Count; i++)
            {
                var op = operations[i];
                trace?.Reach(i);
                if (trace?.Expired() is { } late) { outcome = late; return true; }
                if (op.Op == TransactionOpKind.Check) { RecordCheck(results.Items, op, trace); continue; }
                CompiledCollection compiled;
                if (singleCollection || ReferenceEquals(op.Collection, firstCollection) || string.Equals(op.Collection, firstCollection, StringComparison.Ordinal)) { compiled = firstCompiled!; }
                else { catalog.TryGetCollection(op.Collection!, out compiled!); }

                utcNow = NextWriteTimestamp(databaseKey, db); nowMs = utcNow.ToUnixTimeMilliseconds();
                nowLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf);
                var nowUtf8 = nowBuf[..nowLen];

                if (op.Op == TransactionOpKind.Create)
                {
                    var runEnd = i + 1;
                    while (runEnd < operations.Count && operations[runEnd] is { Op: TransactionOpKind.Create } nextOp
                        && (singleCollection || ReferenceEquals(nextOp.Collection, op.Collection) || string.Equals(nextOp.Collection, op.Collection, StringComparison.Ordinal))) { runEnd++; }

                    var runCount = runEnd - i;
                    if (runCount >= 2 || operations is ForkOperations)
                    {
                        trace?.ReachRun(i);
                        var run = runs[i];
                        if (run.Failure is { } unprepared) { outcome = FailedInRun(trace, run.Failed, unprepared); return true; }
                        if (ExecutePreparedBulkCreateRaw(db, state, databaseKey, compiled, run.Documents, runCount, results, pendingOps, utcNow, nowUtf8, trace, ref stagedDicts, canStageDict: true, cancellationToken, operations as ForkOperations) is { } failedBatch)
                        { outcome = failedBatch; return true; }
                        i = runEnd - 1; continue;
                    }

                    if (op.Data is not { } createData) { outcome = new EngineValidationFailure($"Operation {i} (Create) requires data."); return true; }
                    if (op.Id is not null && !Identifiers.IsValidDocumentId(op.Id)) { outcome = new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage); return true; }
                    if (CheckPayloadText(createData) is { } badText) { outcome = badText; return true; }

                    var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, op.Id, createData, isPartialUpdate: false, existingData: null, timeProvider, unixTimeMs: nowMs);
                    if (preparedOutcome is DocumentValidationError invalid) { outcome = new EngineValidationFailure(invalid.Message); return true; }
                    var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
                    if (!prepared.TextValidated && CheckTypedText(compiled.Schema, createData, partial: false, prepared) is { } nul) { outcome = nul; return true; }

                    var insertOutcome = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, cancellationToken, ref stagedDicts, databaseKey: databaseKey, canStageDict: true);
                    if (RecordWriteFromSnapshot(results, pendingOps, OpLogKinds.DocumentInsert, op, insertOutcome, snapshotUtf8, dataBytes, nowUtf8, Clock.Next()) is { } failedStep) { outcome = failedStep; return true; }
                }
                else if (op.Op == TransactionOpKind.Upsert)
                {
                    if (ExecuteTransactionUpsertRaw(db, state!, databaseKey, compiled, op, results, pendingOps, utcNow, nowUtf8, ref stagedDicts, cancellationToken) is { } failed)
                    { outcome = failed; return true; }
                }
                else
                {
                    ref var fastPatch = ref compiledPatches![i];
                    var updateOutcome = ExecuteDirectPartialTypedUpdate(db, state, compiled, op.Id!, ref fastPatch, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, cancellationToken);
                    if (updateOutcome is StoredDocument updatedDoc) { ObserveWriteTimestamp(databaseKey, updatedDoc.UpdatedAt); }
                    if (RecordWriteFromSnapshot(results, pendingOps, OpLogKinds.DocumentUpdate, op, updateOutcome, snapshotUtf8, dataBytes, nowUtf8, Clock.Next()) is { } failedStep) { outcome = failedStep; return true; }
                }
            }

            trace?.Leave();
            var singleCollectionUtf8 = singleCollection && firstCompiled is not null ? firstCompiled.NameUtf8 : ReadOnlySpan<byte>.Empty;
            var commitOutcome = CommitBatchWriteRaw(db, state, slot, databaseKey, pendingOps, singleEpoch, epochs, nowMs, nowBuf[..nowLen], singleCollectionUtf8, ref deferredCommits, out _, out _, cancellationToken);
            if (commitOutcome is int) { committed = true; PublishTrainedDictionaries(db, databaseKey, stagedDicts); outcome = new TransactionResponse(results.Items); return true; }
            outcome = MapBulkCreateFailure(commitOutcome); return true;
        }
        finally { if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); DiscardStagedDictionaries(db, databaseKey, stagedDicts); } }
    }

    private TransactionOutcome? RecordWriteFromSnapshot(
        TransactionResults results,
        List<PendingOp> pendingOps,
        string opKind,
        TransactionOperation op,
        WriteDocumentOutcome outcome,
        byte[]? snapshotUtf8,
        int dataBytes,
        ReadOnlySpan<byte> nowUtf8,
        long writeHlc) => outcome switch
        {
            StoredDocument doc => BuildPendingWriteOp(opKind, op.Collection, doc, snapshotUtf8, dataBytes, nowUtf8) switch
            {
                PendingOp pending => AppendTxItem(results, pendingOps, pending with { Hlc = writeHlc }, op.Op, op.Collection, doc.Id, doc),
                EngineValidationFailure tooLarge => tooLarge,
            },
            CollectionNotFound nf => nf,
            DocumentNotFound dnf => dnf,
            EngineValidationFailure v => v,
            UniqueConstraintFailure u => u,
            ForeignKeyFailure fk => fk,
            StorageFailure s => s,
        };

    private TransactionOutcome? ExecuteBulkCreateRun(
        sqlite3 db, RawHandleState? state, string databaseKey, CompiledCollection compiled,
        PreparedDocument[] prepared, ForkOperations? fork, TransactionResults results,
        List<PendingOp> pendingOps, TransactionTrace? trace, ref List<(string Collection, ulong DictId)>? stagedDicts,
        bool canStageDict, CancellationToken cancellationToken)
    {
        var utcNow = NextWriteTimestamp(databaseKey, db);
        Span<byte> nowBuf = stackalloc byte[28];
        var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
        return ExecutePreparedBulkCreateRaw(db, state, databaseKey, compiled, prepared, prepared.Length, results, pendingOps, utcNow, nowUtf8, trace, ref stagedDicts, canStageDict, cancellationToken, fork);
    }

    private TransactionOutcome? RecordTxCreate(
        SqliteConnection conn, string databaseKey, CompiledCollection compiled, TransactionOperation op, int index,
        TransactionResults results, List<PendingOp> pendingOps, ref List<(string Collection, ulong DictId)>? stagedDicts, CancellationToken cancellationToken)
    {
        if (op.Data is not { } data) { return new EngineValidationFailure($"Operation {index} (Create) requires data."); }
        if (op.Id is not null && !Identifiers.IsValidDocumentId(op.Id)) { return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage); }
        if (CheckPayloadText(data) is { } badText) { return badText; }
        var prep = DocumentCodec.PrepareForWrite(compiled, op.Id, data, isPartialUpdate: false, existingData: null, timeProvider);
        if (prep is DocumentValidationError invalid) { return new EngineValidationFailure(invalid.Message); }
        var prepared = prep is PreparedDocument ready ? ready : default;
        if (CheckTypedText(compiled.Schema, data, partial: false, prepared) is { } nul) { return nul; }
        var db = SqliteRaw.GetHandle(conn);
        var utcNow = NextWriteTimestamp(databaseKey, db);
        Span<byte> nowBuf = stackalloc byte[28];
        var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
        var write = ExecuteInsertPreparedRaw(db, SqliteAdapter.GetPooledHandleState(db), compiled, prepared, utcNow, nowUtf8, out _, out _, cancellationToken, ref stagedDicts, databaseKey: databaseKey, canStageDict: true);
        return RecordWrite(results, pendingOps, OpLogKinds.DocumentInsert, op, write, Clock.Next());
    }

    private TransactionOutcome? ExecutePreparedBulkCreateRaw(
        sqlite3 db, RawHandleState? state, string databaseKey, CompiledCollection compiled, PreparedDocument[] preparedBatch, int count,
        TransactionResults results, List<PendingOp> pendingOps, DateTimeOffset utcNow, ReadOnlySpan<byte> nowUtf8, TransactionTrace? trace, ref List<(string Collection, ulong DictId)>? stagedDicts, bool canStageDict, CancellationToken cancellationToken, ForkOperations? fork = null)
    {
        if (fork is not null)
        {
            return InsertForkRows(db, state, compiled, preparedBatch, fork, results, pendingOps, utcNow, nowUtf8, cancellationToken);
        }

        var snapshots = ArrayPool<(IReadOnlyDictionary<string, JsonElement> RawData, byte[] SnapshotUtf8)>.Shared.Rent(count);
        try
        {
            string? nowText = null;
            for (var k = 0; k < count; k++)
            {
                ref readonly var p = ref preparedBatch[k];
                var rawData = DocumentCodec.BuildSnapshotAndRawJsonForPrepared(compiled, p, nowUtf8, out var snapshotUtf8, out var dataBytes);
                if (dataBytes > _maxDocumentBytes)
                {
                    nowText ??= Encoding.UTF8.GetString(nowUtf8);
                    var actualBytes = EngineJson.DocumentValueBytesUtf8(p.Id, nowText, nowText, new DocumentSnapshotUtf8(snapshotUtf8, dataBytes));
                    if (actualBytes > _maxDocumentBytes) { return FailedInRun(trace, k, new EngineValidationFailure($"Document is {actualBytes} bytes; the maximum is {_maxDocumentBytes} bytes.")); }
                }
                snapshots[k] = (rawData, snapshotUtf8);
            }

            var needRowids = compiled.HasFtsTable && compiled.HasSearchableFields;
            Span<long> rowids = needRowids ? (count <= 256 ? stackalloc long[count] : new long[count]) : default;
            var hasFtsRows = false;
            var compact = CompactStorageEnabled;
            var dictId = compact ? EnsureBatchDictionaryRaw(db, databaseKey, compiled, preparedBatch, count, ref stagedDicts, canStageDict) : 0UL;

            if (state is { IsExclusiveHot: true } && NativeSqlite.IsAvailable)
            {
                if (ExecuteBulkCreateInsertExclusive(db, state, compiled, preparedBatch, count, nowUtf8, needRowids, rowids, ref hasFtsRows, trace, compact, dictId, cancellationToken) is { } exErr)
                { return exErr; }
            }
            else if (ExecuteBulkInsertRented(db, state, compiled, preparedBatch, count, nowUtf8, needRowids, rowids, ref hasFtsRows, trace, compact, dictId, cancellationToken) is { } rentedErr)
            { return rentedErr; }

            if (hasFtsRows)
            {
                TransactionOutcome? ftsErr;
                if (compiled.IsContentlessFts)
                {
                    Func<bool>? isExpired = trace is null ? null : () => trace.Expired() is not null;
                    var fail = state is { IsExclusiveHot: true } && NativeSqlite.IsAvailable
                        ? CompactWriteHelpers.ExecuteBulkContentlessFtsExclusive(db, state, compiled, preparedBatch, count, rowids, isExpired)
                        : CompactWriteHelpers.ExecuteBulkContentlessFtsRented(db, state, compiled, preparedBatch, count, rowids, isExpired);
                    ftsErr = fail is { } f ? MapBulkFtsFailure(f, trace) : null;
                }
                else
                {
                    ftsErr = state is { IsExclusiveHot: true } && NativeSqlite.IsAvailable
                        ? ExecuteBulkFtsExclusive(db, state, compiled, preparedBatch, count, rowids, trace)
                        : ExecuteBulkFtsRented(db, state, compiled, preparedBatch, count, rowids, trace);
                }
                if (ftsErr is not null) { return ftsErr; }
            }

            var collectionName = compiled.Schema.Name;
            var ts = new DateTimeOffset(utcNow.UtcDateTime, TimeSpan.Zero);
            var firstHlc = count > 0 ? Clock.NextBatch(count, utcNow.ToUnixTimeMilliseconds()) : 0L;
            for (var k = 0; k < count; k++)
            {
                ref readonly var p = ref preparedBatch[k];
                var (rawData, snapshotUtf8) = snapshots[k];
                var pending = DocumentWriteOpFromSnapshot(OpLogKinds.DocumentInsert, collectionName, p.Id, snapshotUtf8);
                results.Items.Add(results.ReturnDocuments
                    ? new TransactionResultItem(TransactionOpKind.Create, collectionName, p.Id, new StoredDocument(p.Id, ts, ts, rawData))
                    : new TransactionResultItem(TransactionOpKind.Create, collectionName, p.Id, null, UpdatedAt: ts));
                pendingOps.Add(pending with { Hlc = firstHlc + k });
            }
            return null;
        }
        finally
        {
            Array.Clear(snapshots, 0, count);
            ArrayPool<(IReadOnlyDictionary<string, JsonElement> RawData, byte[] SnapshotUtf8)>.Shared.Return(snapshots);
        }
    }

    private static bool AreAllExtrasEmpty(CompiledCollection compiled, PreparedDocument[] preparedBatch, int count)
    {
        if (compiled.Schema.Mode != CollectionMode.Hybrid) { return false; }
        for (var k = 0; k < count; k++)
        {
            var extra = preparedBatch[k].ExtraJson;
            if (!ReferenceEquals(extra, "{}") && extra != "{}") { return false; }
        }
        return true;
    }

    private static unsafe TransactionOutcome? ExecuteBulkCreateInsertExclusive(
        sqlite3 db, RawHandleState state, CompiledCollection compiled, PreparedDocument[] preparedBatch, int count,
        ReadOnlySpan<byte> nowUtf8, bool needRowids, Span<long> rowids, ref bool hasFtsRows, TransactionTrace? trace, bool compactStorage, ulong dictId, CancellationToken cancellationToken)
    {
        if (SqliteRaw.BorrowExclusiveStatement(db, state, compiled.InsertPositionalSql, out _, out var pInsert, skipClearBindings: true) is { } prepErr) { return MapBulkCreateFailure(prepErr); }
        if (pInsert == 0) { return ExecuteBulkInsertRented(db, state, compiled, preparedBatch, count, nowUtf8, needRowids, rowids, ref hasFtsRows, trace, compactStorage, dictId, cancellationToken); }

        var pDb = state.DbPtr;
        var useFastStep = !state.HasProgressHandler;
        var allEmptyExtras = AreAllExtrasEmpty(compiled, preparedBatch, count);
        Span<byte> idBuf = stackalloc byte[128];
        fixed (byte* pNow = nowUtf8)
        {
            _ = pNow;
            NativeSqlite.BindUtf8Static(pInsert, 2, nowUtf8);
            NativeSqlite.BindUtf8Static(pInsert, 3, nowUtf8);
            if (allEmptyExtras) { NativeSqlite.BindUtf8Static(pInsert, 4 + compiled.Schema.Fields.Count, "{}"u8); }
            for (var k = 0; k < count; k++)
            {
                if ((k & 31) == 0 && k > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                if ((k & 31) == 31 && trace?.Expired() is { } late) { return late; }
                ref readonly var p = ref preparedBatch[k];
                var rawUtf8 = p.GetSourceUtf8Span();
                fixed (byte* pRaw = rawUtf8)
                {
                    _ = pRaw;
                    if (p.Id.Length <= 128 && Ascii.FromUtf16(p.Id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pInsert, 1, idBuf[..idLen]); }
                    else { NativeSqlite.BindText(pInsert, 1, p.Id); }
                    BindPreparedColumnsNative(pInsert, compiled, p, rawUtf8, startIndex: 4, skipExtraBind: allEmptyExtras, compactStorage: compactStorage, dictId: dictId);
                    var rc = useFastStep ? NativeSqlite.StepFast(pInsert) : NativeSqlite.Step(pInsert);
                    if (rc != raw.SQLITE_DONE) { var mapped = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, compiled.InsertPositionalSql); return FailedInRun(trace, k, MapBulkCreateFailure(mapped)); }
                    if (needRowids && HasSearchText(in p)) { rowids[k] = pDb != 0 ? NativeSqlite.LastInsertRowid(pDb) : raw.sqlite3_last_insert_rowid(db); hasFtsRows = true; }
                    var resetRc = NativeSqlite.Reset(pInsert);
                    if (resetRc != raw.SQLITE_OK) { var mapped = SqliteRaw.MapError(db, resetRc); SqliteRaw.EvictExclusiveStatement(state, compiled.InsertPositionalSql); return FailedInRun(trace, k, MapBulkCreateFailure(mapped)); }
                }
            }
        }
        return null;
    }

    private static unsafe TransactionOutcome? ExecuteBulkFtsExclusive(
        sqlite3 db, RawHandleState state, CompiledCollection compiled, PreparedDocument[] preparedBatch, int count, ReadOnlySpan<long> rowids, TransactionTrace? trace)
    {
        if (SqliteRaw.BorrowExclusiveStatement(db, state, compiled.FtsUpsertPositionalSql, out _, out var pFts, skipClearBindings: true) is { } ftsPrepErr) { return MapBulkCreateFailure(ftsPrepErr); }
        if (pFts == 0) { return ExecuteBulkFtsRented(db, state, compiled, preparedBatch, count, rowids, trace); }

        var useFastStep = !state.HasProgressHandler;
        Span<byte> idBuf = stackalloc byte[128];
        for (var k = 0; k < count; k++)
        {
            ref readonly var p = ref preparedBatch[k];
            if ((k & 31) == 31 && trace?.Expired() is { } late) { return late; }
            if (!HasSearchText(in p)) { continue; }
            NativeSqlite.BindInt64(pFts, 1, rowids[k]);
            if (p.Id.Length <= 128 && Ascii.FromUtf16(p.Id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pFts, 2, idBuf[..idLen]); }
            else { NativeSqlite.BindText(pFts, 2, p.Id); }
            int rc;
            if (p.SearchTextUtf8Length > 0)
            {
                var ftsUtf8 = p.SearchTextUtf8.AsSpan(0, p.SearchTextUtf8Length);
                fixed (byte* pFtsData = ftsUtf8) { _ = pFtsData; NativeSqlite.BindUtf8Static(pFts, 3, ftsUtf8); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
            }
            else { NativeSqlite.BindText(pFts, 3, p.SearchText); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
            if (rc != raw.SQLITE_DONE) { var mapped = SqliteRaw.MapError(db, rc); SqliteRaw.EvictExclusiveStatement(state, compiled.FtsUpsertPositionalSql); return FailedInRun(trace, k, MapBulkCreateFailure(mapped)); }
            var resetRc = NativeSqlite.Reset(pFts);
            if (resetRc != raw.SQLITE_OK) { var mapped = SqliteRaw.MapError(db, resetRc); SqliteRaw.EvictExclusiveStatement(state, compiled.FtsUpsertPositionalSql); return FailedInRun(trace, k, MapBulkCreateFailure(mapped)); }
        }
        return null;
    }

    private static unsafe TransactionOutcome? ExecuteBulkInsertRented(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, PreparedDocument[] preparedBatch, int count,
        ReadOnlySpan<byte> nowUtf8, bool needRowids, Span<long> rowids, ref bool hasFtsRows, TransactionTrace? trace, bool compactStorage, ulong dictId, CancellationToken cancellationToken)
    {
        if (SqliteRaw.RentStatement(db, state, compiled.InsertPositionalSql, out var insertLease, skipClearBindings: true) is { } prepErr) { return MapBulkCreateFailure(prepErr); }
        var insertHealthy = false;
        try
        {
            var insertStmt = insertLease.Stmt!;
            if (NativeSqlite.IsAvailable)
            {
                var stmtAdded = false; var dbAdded = false;
                try
                {
                    var pInsert = insertLease.StmtPtr;
                    if (pInsert == 0) { insertStmt.DangerousAddRef(ref stmtAdded); pInsert = insertStmt.DangerousGetHandle(); }
                    nint pDb = 0;
                    if (needRowids)
                    {
                        if (state is { DbPtr: > 0 } s) { pDb = s.DbPtr; }
                        else { db.DangerousAddRef(ref dbAdded); pDb = db.DangerousGetHandle(); }
                    }
                    var useFastStep = state is { HasProgressHandler: false };
                    var allEmptyExtras = AreAllExtrasEmpty(compiled, preparedBatch, count);
                    Span<byte> idBuf = stackalloc byte[128];
                    fixed (byte* pNow = nowUtf8)
                    {
                        _ = pNow;
                        NativeSqlite.BindUtf8Static(pInsert, 2, nowUtf8);
                        NativeSqlite.BindUtf8Static(pInsert, 3, nowUtf8);
                        if (allEmptyExtras) { NativeSqlite.BindUtf8Static(pInsert, 4 + compiled.Schema.Fields.Count, "{}"u8); }
                        for (var k = 0; k < count; k++)
                        {
                            if ((k & 31) == 0 && k > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                            if ((k & 31) == 31 && trace?.Expired() is { } late) { return late; }
                            ref readonly var p = ref preparedBatch[k];
                            var rawUtf8 = p.GetSourceUtf8Span();
                            fixed (byte* pRaw = rawUtf8)
                            {
                                _ = pRaw;
                                if (p.Id.Length <= 128 && Ascii.FromUtf16(p.Id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pInsert, 1, idBuf[..idLen]); }
                                else { NativeSqlite.BindText(pInsert, 1, p.Id); }
                                BindPreparedColumnsNative(pInsert, compiled, p, rawUtf8, startIndex: 4, skipExtraBind: allEmptyExtras, compactStorage: compactStorage, dictId: dictId);
                                var rc = useFastStep ? NativeSqlite.StepFast(pInsert) : NativeSqlite.Step(pInsert);
                                if (rc != raw.SQLITE_DONE) { return FailedInRun(trace, k, MapBulkCreateFailure(SqliteRaw.MapError(db, rc))); }
                                if (needRowids && HasSearchText(in p)) { rowids[k] = NativeSqlite.LastInsertRowid(pDb); hasFtsRows = true; }
                                NativeSqlite.Reset(pInsert);
                            }
                        }
                    }
                }
                finally { if (dbAdded) { db.DangerousRelease(); } if (stmtAdded) { insertStmt.DangerousRelease(); } }
            }
            else
            {
                SqliteRaw.BindUtf8(insertStmt, 2, nowUtf8); SqliteRaw.BindUtf8(insertStmt, 3, nowUtf8);
                for (var k = 0; k < count; k++)
                {
                    if ((k & 31) == 0 && k > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                    if ((k & 31) == 31 && trace?.Expired() is { } late) { return late; }
                    ref readonly var p = ref preparedBatch[k];
                    raw.sqlite3_bind_text(insertStmt, 1, p.Id);
                    BindPreparedColumns(insertStmt, compiled, p, startIndex: 4, compactStorage: compactStorage, dictId: dictId);
                    if (SqliteRaw.StepDone(db, insertStmt) is { } stepErr) { return FailedInRun(trace, k, MapBulkCreateFailure(stepErr)); }
                    if (needRowids && HasSearchText(in p)) { rowids[k] = raw.sqlite3_last_insert_rowid(db); hasFtsRows = true; }
                    raw.sqlite3_reset(insertStmt);
                }
            }
            insertHealthy = true; return null;
        }
        finally { insertLease.Return(insertHealthy, alreadyReset: insertHealthy && NativeSqlite.IsAvailable); }
    }

    private static unsafe TransactionOutcome? ExecuteBulkFtsRented(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, PreparedDocument[] preparedBatch, int count, ReadOnlySpan<long> rowids, TransactionTrace? trace)
    {
        if (SqliteRaw.RentStatement(db, state, compiled.FtsUpsertPositionalSql, out var ftsLease, skipClearBindings: true) is { } ftsPrepErr) { return MapBulkCreateFailure(ftsPrepErr); }
        var ftsHealthy = false;
        try
        {
            var ftsStmt = ftsLease.Stmt!;
            if (NativeSqlite.IsAvailable)
            {
                var ftsAdded = false;
                try
                {
                    var pFts = ftsLease.StmtPtr;
                    if (pFts == 0) { ftsStmt.DangerousAddRef(ref ftsAdded); pFts = ftsStmt.DangerousGetHandle(); }
                    var useFastStep = state is { HasProgressHandler: false };
                    Span<byte> idBuf = stackalloc byte[128];
                    for (var k = 0; k < count; k++)
                    {
                        ref readonly var p = ref preparedBatch[k];
                        if ((k & 31) == 31 && trace?.Expired() is { } late) { return late; }
                        if (!HasSearchText(in p)) { continue; }
                        NativeSqlite.BindInt64(pFts, 1, rowids[k]);
                        if (p.Id.Length <= 128 && Ascii.FromUtf16(p.Id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pFts, 2, idBuf[..idLen]); }
                        else { NativeSqlite.BindText(pFts, 2, p.Id); }
                        int rc;
                        if (p.SearchTextUtf8Length > 0)
                        {
                            var ftsUtf8 = p.SearchTextUtf8.AsSpan(0, p.SearchTextUtf8Length);
                            fixed (byte* pFtsData = ftsUtf8) { _ = pFtsData; NativeSqlite.BindUtf8Static(pFts, 3, ftsUtf8); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
                        }
                        else { NativeSqlite.BindText(pFts, 3, p.SearchText); rc = useFastStep ? NativeSqlite.StepFast(pFts) : NativeSqlite.Step(pFts); }
                        if (rc != raw.SQLITE_DONE) { return FailedInRun(trace, k, MapBulkCreateFailure(SqliteRaw.MapError(db, rc))); }
                        NativeSqlite.Reset(pFts);
                    }
                }
                finally { if (ftsAdded) { ftsStmt.DangerousRelease(); } }
            }
            else
            {
                for (var k = 0; k < count; k++)
                {
                    ref readonly var p = ref preparedBatch[k];
                    if ((k & 31) == 31 && trace?.Expired() is { } late) { return late; }
                    if (!HasSearchText(in p)) { continue; }
                    raw.sqlite3_bind_int64(ftsStmt, 1, rowids[k]); raw.sqlite3_bind_text(ftsStmt, 2, p.Id);
                    if (p.SearchTextUtf8Length > 0) { raw.sqlite3_bind_text(ftsStmt, 3, p.SearchTextUtf8.AsSpan(0, p.SearchTextUtf8Length)); }
                    else { raw.sqlite3_bind_text(ftsStmt, 3, p.SearchText); }
                    if (SqliteRaw.StepDone(db, ftsStmt) is { } ftsStepErr) { return FailedInRun(trace, k, MapBulkCreateFailure(ftsStepErr)); }
                    raw.sqlite3_reset(ftsStmt);
                }
            }
            ftsHealthy = true; return null;
        }
        finally { ftsLease.Return(ftsHealthy, alreadyReset: ftsHealthy && NativeSqlite.IsAvailable); }
    }

    private static bool HasSearchText(in PreparedDocument prepared) =>
        prepared.SearchTextUtf8Length > 0 || prepared.SearchText.Length > 0;

    private static TransactionOutcome MapBulkCreateFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => new StorageFailure("Unexpected write outcome."),
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static SqliteWriteOutcome? ApplyBulkFtsChanges(sqlite3 db, CompiledCollection compiled, List<BulkFtsChange> changes) =>
        CompactWriteHelpers.ApplyBulkFtsChanges(db, compiled, changes);

    private static string ComputeRawSearchText(IReadOnlyList<FieldDefinition> fields, sqlite3_stmt stmt, Dictionary<string, JsonElement>? extras, PatchedColumn?[]? patchedByIndex, bool indexExtra)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (!field.Searchable) { continue; }
            if (patchedByIndex is not null && patchedByIndex[i] is { } patched) { DocumentCodec.AppendSearchValue(sb, patched.Element, includeScalars: true); continue; }
            var ordinal = 3 + i;
            if (raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL) { continue; }
            switch (field.Type)
            {
                case FieldType.Text or FieldType.DateTime or FieldType.Ref: DocumentCodec.AppendToken(sb, raw.sqlite3_column_text(stmt, ordinal).utf8_to_string()); break;
                case FieldType.Whole: DocumentCodec.AppendToken(sb, raw.sqlite3_column_int64(stmt, ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
                case FieldType.Real: DocumentCodec.AppendToken(sb, raw.sqlite3_column_double(stmt, ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
                case FieldType.Bool: DocumentCodec.AppendToken(sb, raw.sqlite3_column_int64(stmt, ordinal) != 0 ? "true" : "false"); break;
                case FieldType.Json:
                    var rawUtf8 = DocumentCodec.DecodeColJson(stmt, 0, ordinal, out _);
                    try { DocumentCodec.AppendSearchValue(sb, EngineJson.ParseStandalone(rawUtf8), includeScalars: true); }
                    catch (JsonException) { DocumentCodec.AppendToken(sb, Encoding.UTF8.GetString(rawUtf8)); }
                    break;
            }
        }
        if (indexExtra && extras is not null) { foreach (var kvp in extras) { DocumentCodec.AppendSearchValue(sb, kvp.Value, includeScalars: false); } }
        return sb.ToString();
    }

    private static EngineValidationFailure? CheckPayloadText(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) { return null; }
        var rawBytes = JsonMarshal.GetRawUtf8Value(payload);
        return HasUnpairedSurrogateEscape(rawBytes)
            ? new EngineValidationFailure("Document payload contains an unpaired UTF-16 surrogate escape.")
            : null;
    }

    internal static bool HasUnpairedSurrogateEscape(ReadOnlySpan<byte> json)
    {
        var i = json.IndexOf((byte)'\\');
        while (i >= 0)
        {
            var next = i + 2;
            if (json[i + 1] == (byte)'u')
            {
                var unit = ReadHex4(json.Slice(i + 2, 4));
                next = i + 6;
                if (unit is >= 0xDC00 and <= 0xDFFF) { return true; }
                if (unit is >= 0xD800 and <= 0xDBFF)
                {
                    if (next + 6 > json.Length || json[next] != (byte)'\\' || json[next + 1] != (byte)'u' || ReadHex4(json.Slice(next + 2, 4)) is < 0xDC00 or > 0xDFFF)
                    {
                        return true;
                    }
                    next += 6;
                }
            }

            var rest = json[next..].IndexOf((byte)'\\');
            i = rest < 0 ? -1 : next + rest;
        }
        return false;
    }

    private static int ReadHex4(ReadOnlySpan<byte> digits)
    {
        var value = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[i];
            value = (value << 4) | digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - '0',
                >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
                _ => digit - 'A' + 10,
            };
        }
        return value;
    }
}
