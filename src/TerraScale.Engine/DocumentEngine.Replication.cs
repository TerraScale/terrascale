using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly ConcurrentDictionary<string, byte> _opLogDisabledDbs = new(StringComparer.Ordinal);

    public string NodeId => nodeId;

    public HybridLogicalClock Clock { get; } = new(timeProvider);

    public void SetDatabaseOpLogPersistence(string databaseKey, bool enabled)
    {
        if (enabled)
        {
            _opLogDisabledDbs.TryRemove(databaseKey, out _);
        }
        else
        {
            _opLogDisabledDbs[databaseKey] = 0;
        }
    }

    public bool IsDatabaseOpLogPersistenceEnabled(string databaseKey) =>
        _opLogDisabledDbs.IsEmpty || !_opLogDisabledDbs.ContainsKey(databaseKey);

    public async ValueTask<ApplyRemoteOpOutcome> ApplyRemoteOpAsync(
        string databaseKey,
        OpLogEntry entry,
        long sourceRestoreEpoch,
        CancellationToken cancellationToken = default)
    {
        var batch = await ApplyRemoteBatchAsync(databaseKey, [entry], sourceRestoreEpoch, cancellationToken: cancellationToken).ConfigureAwait(false);
        return batch switch
        {
            ApplyRemoteBatchResult result => result.LastOutcome ?? new RemoteOpDeferred(entry.OpId, "Op was not processed."),
            ApplyRemoteBatchPartial partial => partial.Failure,
            StorageFailure failure => failure,
        };
    }

    public async ValueTask<ApplyRemoteBatchOutcome> ApplyRemoteBatchAsync(
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        long sourceRestoreEpoch,
        string? sourcePeerNode = null,
        PeerCursorAdvance cursorAdvance = PeerCursorAdvance.ToLastProcessed,
        IReadOnlyList<OpLogSkip>? skipped = null,
        CancellationToken cancellationToken = default)
    {
        var isSystem = string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal);
        var epoch = TombstoneEpoch(databaseKey);
        PeerCursorOutcome tombstoneRead = IsPlatformDatabaseKey(databaseKey) ? 0L : await ReadTombstoneHlcAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var (tombstoneHlc, tombstoneFailure) = tombstoneRead switch
        {
            long hlc => (hlc, (StorageFailure?)null),
            StorageFailure f => (0L, f),
        };
        if (tombstoneFailure is { } readFailure)
        {
            return readFailure;
        }

        var allTombstoned = AllTombstoned(entries, tombstoneHlc);
        if (tombstoneHlc > 0 && !allTombstoned)
        {
            var gate = await SettlePendingDeleteBeforeNewerOpsAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            switch (gate)
            {
                case StorageFailure pendingFailure:
                    return pendingFailure;
                case PendingDeleteBlocks blocked:
                    return StalledResult(entries, blocked.Reason);
            }
        }

        if (tombstoneHlc > 0 && allTombstoned)
        {
            return TombstonedResult(entries, tombstoneHlc);
        }

        var hadBacklog = _databaseBacklogs.ContainsKey(databaseKey) || _persistedBacklogs.ContainsKey(databaseKey);
        var effectiveSkipped = skipped ?? [];
        var outcome = entries.Count > MaxCleanBatchOps && IsNonDecreasingSeq(entries)
            ? await ApplyRemoteBatchChunkedAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, effectiveSkipped, tombstoneHlc, epoch, cancellationToken).ConfigureAwait(false)
            : await ApplyRemoteBatchGatedAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, effectiveSkipped, tombstoneHlc, epoch, cancellationToken).ConfigureAwait(false);
        if (hadBacklog || _databaseBacklogs.ContainsKey(databaseKey) || _persistedBacklogs.ContainsKey(databaseKey))
        {
            await SyncBacklogRegistryAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        }

        if (isSystem && outcome is not StorageFailure)
        {
            await RunPendingDatabaseDeletePassAsync(cancellationToken).ConfigureAwait(false);
        }

        return outcome;
    }

    private async ValueTask<ApplyRemoteBatchOutcome> ApplyRemoteBatchGatedAsync(
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        long sourceRestoreEpoch,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip> skipped,
        long tombstoneHlc,
        long tombstoneEpoch,
        CancellationToken cancellationToken)
    {
        var tally = new RemoteBatchTally(sourcePeerNode) { DatabaseKey = databaseKey };
        var rawApplied = false;
        try
        {
            await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (TombstoneEpoch(databaseKey) != tombstoneEpoch)
            {
                return StalledResult(entries, $"A delete of '{databaseKey}' was recorded while this batch waited for the database; the batch is retried from the same cursor.");
            }

            if (tombstoneHlc > 0 && AllTombstoned(entries, tombstoneHlc))
            {
                return TombstonedResult(entries, tombstoneHlc);
            }

            if (tombstoneHlc == 0 && entries.Count is > 0 and <= MaxCleanBatchOps && _hot.TryEnterReader(databaseKey) is { } hotSlot)
            {
                try
                {
                    if (hotSlot.RestoreEpoch != sourceRestoreEpoch)
                    {
                        return StalledResult(entries, $"'{databaseKey}' is at restore epoch {hotSlot.RestoreEpoch}; the batch belongs to restore epoch {sourceRestoreEpoch} and is not applied.");
                    }

                    var rawOutcome = TryApplyCleanBatchRaw(hotSlot, tally, databaseKey, entries, sourcePeerNode, cursorAdvance, skipped, cancellationToken);
                    switch (rawOutcome)
                    {
                        case RawBatchApplied:
                            rawApplied = true;
                            return tally.ToResult();
                        case StorageFailure failure:
                            return failure;
                        case RawBatchFallback:
                            break;
                    }
                }
                finally
                {
                    hotSlot.ExitReader();
                }
            }

            tally.AnnounceTo(
                (applied, changing) => RaiseRemoteApplied(databaseKey, applied, changing),
                timeProvider,
                IsPlatformDatabaseKey(databaseKey) ? TimeSpan.Zero : RemoteAnnounceInterval);
            var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken, copying: true).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await ApplyAtRestoreEpochAsync(conn, tally, databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, skipped, tombstoneHlc, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            if (rawApplied)
            {
                if (tally.AppliedEntries.Count > 0)
                {
                    RaiseRemoteApplied(databaseKey, tally.AppliedEntries, FrozenSet<long>.Empty);
                }
            }
            else
            {
                tally.AnnouncePending();
            }

            RaiseRemoteSuperseded(tally);
        }
    }

    private async ValueTask<ApplyRemoteBatchOutcome> ApplyAtRestoreEpochAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        long sourceRestoreEpoch,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip> skipped,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        PeerCursorOutcome held = _hot.Peek(databaseKey) is { State: HotState.Hot } hotSlot
            ? hotSlot.RestoreEpoch
            : await ReadMetaLongAsync(conn, null, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        var refused = held switch
        {
            long epoch when epoch == sourceRestoreEpoch => (ApplyRemoteBatchOutcome?)null,
            long epoch => StalledResult(entries, $"'{databaseKey}' is at restore epoch {epoch}; the batch belongs to restore epoch {sourceRestoreEpoch} and is not applied."),
            StorageFailure failure => failure,
        };
        if (refused is { } outcome)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            return outcome;
        }

        return await RunApplyRemoteBatchAsync(conn, tally, databaseKey, entries, sourcePeerNode, cursorAdvance, skipped, tombstoneHlc, cancellationToken).ConfigureAwait(false);
    }

    private static bool AllTombstoned(IReadOnlyList<OpLogEntry> entries, long tombstoneHlc)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { } entry && entry.Hlc > tombstoneHlc)
            {
                return false;
            }
        }

        return true;
    }

    private static ApplyRemoteBatchResult TombstonedResult(IReadOnlyList<OpLogEntry> entries, long tombstoneHlc)
    {
        var tally = new RemoteBatchTally(null);
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { } entry)
            {
                tally.Superseded(entry, new RemoteOpSuperseded(entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete));
            }
        }

        return tally.ToResult() with { OnlyDeleted = true };
    }

    private static ApplyRemoteBatchResult StalledResult(IReadOnlyList<OpLogEntry> entries, string reason)
    {
        var tally = new RemoteBatchTally(null);
        var first = entries.FirstOrDefault(static entry => entry is not null);
        tally.Stalled(new RemoteOpDeferred(first?.OpId ?? string.Empty, reason), reason);
        return tally.ToResult();
    }

    public async ValueTask<ReadOpLogSkipsOutcome> ReadForeignOpsAsync(
        string databaseKey,
        long afterSeq,
        long uptoSeq,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || uptoSeq <= afterSeq || !Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return Array.Empty<OpLogSkip>();
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => Array.Empty<OpLogSkip>(),
            SqliteConnection conn => await RunReadForeignOpsAsync(conn, afterSeq, uptoSeq, limit, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<DatabaseSummaryOutcome> GetReplicationSummaryAsync(
        string databaseKey,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new DatabaseReplicationSummary(databaseKey, 0, 0, []);
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => new DatabaseReplicationSummary(databaseKey, 0, 0, []),
            SqliteConnection conn => await RunGetSummaryAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public ValueTask<DatabaseSummaryOutcome> GetHeldReplicationSummaryAsync(
        string databaseKey,
        CancellationToken cancellationToken = default) =>
        ReadHeldSummaryAsync(databaseKey, withOrigins: true, cancellationToken);

    public ValueTask<DatabaseSummaryOutcome> GetHeldLastPositionAsync(
        string databaseKey,
        CancellationToken cancellationToken = default) =>
        ReadHeldSummaryAsync(databaseKey, withOrigins: false, cancellationToken);

    private async ValueTask<DatabaseSummaryOutcome> ReadHeldSummaryAsync(string databaseKey, bool withOrigins, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new DatabaseReplicationSummary(databaseKey, 0, 0, []) { Origins = new Dictionary<string, long>(StringComparer.Ordinal) };
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => new DatabaseReplicationSummary(databaseKey, 0, 0, []) { Origins = new Dictionary<string, long>(StringComparer.Ordinal) },
            SqliteConnection conn => await RunGetHeldSummaryAsync(conn, databaseKey, withOrigins, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<PeerCursorOutcome> GetOriginMaxHlcAsync(
        string databaseKey,
        string originNode,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return 0L;
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => 0L,
            SqliteConnection conn => await RunGetOriginMaxHlcAsync(conn, originNode, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<CheckWatermarkOutcome> HasReachedBookmarkAsync(
        string databaseKey,
        CausalBookmark bookmark,
        CancellationToken cancellationToken = default)
    {
        if (_hot.Peek(databaseKey) is { State: HotState.Hot } slot
            && ((slot.TryGetOriginWatermark(bookmark.OriginNode, out var cached)
                    && HasReached(bookmark, new OpLogStats(cached.MaxSeq, cached.MaxHlc)))
                || (!string.Equals(bookmark.OriginNode, nodeId, StringComparison.Ordinal)
                    && slot.HasConfirmedRemoteBookmark(bookmark.OriginNode, bookmark.Hlc))))
        {
            return true;
        }

        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return false;
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => false,
            SqliteConnection conn => await RunHasReachedBookmarkAsync(conn, databaseKey, bookmark, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public ValueTask<ExportSnapshotOutcome> ExportSnapshotAsync(
        string databaseKey,
        string destinationFilePath,
        CancellationToken cancellationToken = default) =>
        ExportSnapshotAsync(databaseKey, destinationFilePath, durable: true, cancellationToken);

    public ValueTask<ExportSnapshotOutcome> ExportSnapshotAsync(
        string databaseKey,
        string destinationFilePath,
        bool durable,
        CancellationToken cancellationToken = default) =>
        ExportSnapshotAsync(databaseKey, destinationFilePath, durable, scrubSql: null, paced: null, cancellationToken);

    public async ValueTask<ImportSnapshotOutcome> ImportSnapshotAsync(
        string databaseKey,
        string sourceSnapshotPath,
        string? sourcePeerNode = null,
        bool takesOlder = false,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var tombstoned = await SnapshotPredatesTombstoneAsync(databaseKey, sourceSnapshotPath, cancellationToken).ConfigureAwait(false);
        var tombstoneVerdict = tombstoned switch
        {
            bool predates => predates ? (ImportSnapshotOutcome?)new SnapshotImportRejected(databaseKey, 0) : null,
            StorageFailure failure => failure,
        };
        if (tombstoneVerdict is { } rejected)
        {
            return rejected;
        }

        if (!takesOlder || DatabaseExists(databaseKey))
        {
            var older = await SnapshotPredatesTombstoneAsync(databaseKey, sourceSnapshotPath, cancellationToken, holdsOlder: true).ConfigureAwait(false);
            if (older is not false)
            {
                return older is StorageFailure unread ? unread : new SnapshotOutdated(databaseKey);
            }
        }

        var local = await ReadLocalLastSeqAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return local switch
        {
            0L => await RestoreSnapshotAsync(databaseKey, sourceSnapshotPath, sourcePeerNode, cancellationToken).ConfigureAwait(false),
            long lastSeq => new SnapshotImportRejected(databaseKey, lastSeq),
            StorageFailure f => f,
        };
    }

    private async ValueTask<PeerCursorOutcome> ReadLocalLastSeqAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!DatabaseExists(databaseKey))
        {
            return 0L;
        }

        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadLocalLastSeqAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<ImportSnapshotOutcome> RestoreSnapshotAsync(
        string databaseKey,
        string sourceSnapshotPath,
        string? sourcePeerNode,
        CancellationToken cancellationToken)
    {
        var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!exclusive.Acquired)
        {
            return new StorageFailure($"Database '{databaseKey}' has {exclusive.ActiveReaders} active reader(s); snapshot import deferred.");
        }

        SqliteRestoreOutcome restored;
        try
        {
            var targetPath = DatabasePath(databaseKey);
            var replaced = await ReadReplacedEpochAsync(targetPath, exclusive, cancellationToken).ConfigureAwait(false);
            if (replaced is not long currentEpoch)
            {
                return replaced switch
                {
                    StorageFailure failure => failure,
                    long => new StorageFailure("The epoch of the database being replaced could not be read."),
                };
            }

            var incomingEpoch = await ReadSnapshotEpochAsync(sourceSnapshotPath, cancellationToken).ConfigureAwait(false);
            if (incomingEpoch < currentEpoch)
            {
                return new SnapshotImportRejected(databaseKey, 0);
            }

            ForgetHot(databaseKey);
            if (EnsureParentDirectory(targetPath) is { } directoryFailure)
            {
                return new StorageFailure(directoryFailure.Detail);
            }

            restored = await SqliteAdapter.RestoreFromFileAsync(
                sourceSnapshotPath,
                targetPath,
                cancellationToken,
                (conn, ct) => PrepareImportTargetAsync(conn, sourcePeerNode, ct)).ConfigureAwait(false);
            ForgetHot(databaseKey);
        }
        finally
        {
            EndExclusive(exclusive);
        }

        return restored switch
        {
            SqliteRestoreCompleted => await FinishImportAsync(databaseKey, CancellationToken.None).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private readonly record struct OpLogStats(long LastSeq, long MaxHlc);

    private readonly union OpLogStatsOutcome(OpLogStats, StorageFailure);

    private readonly union DocumentOpOutcome(PendingOp, EngineValidationFailure);

    private DocumentOpOutcome DocumentWriteOp(string kind, string collection, StoredDocument doc) =>
        DocumentWriteOp(kind, collection, doc, QueryCompiler.FormatTimestamp(doc.CreatedAt), QueryCompiler.FormatTimestamp(doc.UpdatedAt));

    private DocumentOpOutcome DocumentWriteOp(string kind, string collection, StoredDocument doc, string createdAt, string updatedAt)
    {
        var snapshot = EngineJson.SerializeDocumentSnapshotUtf8(doc.Id, createdAt, updatedAt, doc.Data);
        var bytes = snapshot.DataBytes > _maxDocumentBytes ? EngineJson.DocumentValueBytesUtf8(doc.Id, createdAt, updatedAt, snapshot) : snapshot.DataBytes;
        return bytes > _maxDocumentBytes
            ? new EngineValidationFailure($"Document is {bytes} bytes; the maximum is {_maxDocumentBytes} bytes.")
            : new PendingOp(kind, collection, doc.Id, string.Empty, 0, snapshot.Utf8Json);
    }

    private static PendingOp DocumentDeleteOp(string collection, DocumentDeleted deleted, long hlc) =>
        new(OpLogKinds.DocumentDelete, collection, deleted.Id, EngineJson.SerializeDocumentDelete(new DocumentDeletePayload(deleted.Id, deleted.Refs)), hlc);

    private async ValueTask<SqliteWriteOutcome> CommitWithOpLogAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        List<PendingOp> ops,
        OpLogEntry? appended,
        CancellationToken cancellationToken)
    {
        if (LocalCommitRefusal(databaseKey) is { } refused)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return refused;
        }

        var (strong, modeKnown) = await StrongCommitsForAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!modeKnown)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new SqliteBusy(StrongUnavailableDetail);
        }

        var keepEntries = HasLocalCommitListeners || strong is not null;

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        List<OpLogEntry>? entries = null;
        long maxSeq = 0;
        long maxHlc = 0;
        var hasDdl = false;
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind is OpLogKinds.CollectionCreate or OpLogKinds.CollectionDrop)
            {
                hasDdl = true;
                break;
            }
        }

        if (!hasDdl)
        {
            if (IsDatabaseOpLogPersistenceEnabled(databaseKey))
            {
                var epochs = new LocalEpochs(HistoriesFor(databaseKey));
                var opEpochs = new CollectionEpoch[ops.Count];
                for (var i = 0; i < ops.Count; i++)
                {
                    var read = await LocalEpochAsync(conn, tx, databaseKey, ops[i].Collection, epochs, cancellationToken).ConfigureAwait(false);
                    if (read is StorageFailure readFailure)
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return new SqliteStorageFailure(readFailure.Detail);
                    }

                    opEpochs[i] = read is CollectionEpoch found ? found : CollectionEpoch.None;
                }

                if (keepEntries) { entries = new List<OpLogEntry>(ops.Count); }
                var db = SqliteRaw.GetHandle(conn);
                var written = OpLogWriter.AppendLocalBatchRaw(
                    db, SqliteAdapter.GetPooledHandleState(db), nodeId, Clock, ops, CollectionEpoch.None, opEpochs, now, timeProvider, entries, out maxSeq, out maxHlc, cancellationToken, CompactStorageEnabled);
                if (written is not int)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return written;
                }
            }
            else if (HasLocalCommitListeners && ops.Count > 0)
            {
                entries = OpLogWriter.CreateTransientEntries(nodeId, Clock, ops, CollectionEpoch.None, null, now, timeProvider);
            }
        }
        else
        {
            var epochs = new LocalEpochs(HistoriesFor(databaseKey));
            entries = new List<OpLogEntry>(ops.Count);
            for (var i = 0; i < ops.Count; i++)
            {
                var recorded = await RecordLocalOpAsync(conn, tx, databaseKey, ops[i], epochs, now, cancellationToken).ConfigureAwait(false);
                var failure = recorded switch
                {
                    OpLogEntry entry => CollectEntry(entries, entry),
                    SqliteUniqueViolation u => u,
                    SqliteForeignKeyViolation fk => fk,
                    SqliteConstraintViolation c => c,
                    SqliteBusy b => b,
                    SqliteStorageFailure f => (SqliteWriteOutcome?)f,
                };
                if (failure is { } failed)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return failed;
                }
            }

            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].Seq > maxSeq) { maxSeq = entries[i].Seq; }
                if (entries[i].Hlc > maxHlc) { maxHlc = entries[i].Hlc; }
            }
        }

        if (appended is not null)
        {
            entries = [appended, .. entries ?? []];
            maxSeq = Math.Max(maxSeq, appended.Seq);
            maxHlc = Math.Max(maxHlc, appended.Hlc);
        }

        long committedEpoch = 0;
        if (entries is { Count: > 0 })
        {
            if (_hot.Peek(databaseKey) is { State: HotState.Hot } hotEpochSlot)
            {
                committedEpoch = hotEpochSlot.RestoreEpoch;
            }
            else
            {
                var epochRead = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
                if (epochRead is StorageFailure unreadEpoch)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new SqliteStorageFailure(unreadEpoch.Detail);
                }

                committedEpoch = epochRead is long epoch ? epoch : 0L;
            }
        }

        if (HasQueueOp(ops) && !IsQueueCommitAllowed(databaseKey))
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new SqliteBusy(QueueOwnerUnavailableDetail);
        }

        var commit = strong is not null && entries is { Count: > 0 }
            ? await CommitStrongAsync(strong, conn, tx, databaseKey, entries, cancellationToken).ConfigureAwait(false)
            : await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int rows => OnLocalBatchCommitted(databaseKey, ops, entries, hasDdl, maxSeq, maxHlc, rows, committedEpoch),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private SqliteWriteOutcome OnLocalBatchCommitted(string databaseKey, List<PendingOp> ops, List<OpLogEntry>? entries, bool hasDdl, long maxSeq, long maxHlc, int rows, long restoreEpoch)
    {
        InvalidateChangedCatalog(databaseKey, ops);
        BumpDatabaseWriteEpoch(databaseKey);
        if (maxSeq > 0 && _hot.Peek(databaseKey) is { } slot)
        {
            slot.UpdateOriginWatermark(nodeId, maxSeq, maxHlc);
        }

        if (entries is not { Count: > 0 })
        {
            return rows;
        }

        if (hasDdl)
        {
            DrainAfterLocalSchemaChange(databaseKey, entries);
        }

        return RaiseLocalCommit(databaseKey, entries, rows, restoreEpoch);
    }

    private async ValueTask<OpLogAppendOutcome> RecordLocalOpAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        PendingOp op,
        LocalEpochs epochs,
        string now,
        CancellationToken cancellationToken)
    {
        var read = await LocalEpochAsync(conn, tx, databaseKey, op.Collection, epochs, cancellationToken).ConfigureAwait(false);
        if (read is StorageFailure readFailure)
        {
            return new SqliteStorageFailure(readFailure.Detail);
        }

        var epoch = read is CollectionEpoch found ? found : CollectionEpoch.None;
        var rawPayload = OpLogWriter.ResolvePayloadText(in op);
        var payload = op.Kind is OpLogKinds.CollectionCreate or OpLogKinds.CollectionDrop ? EngineJson.StampDdlEpoch(rawPayload, epoch) : rawPayload;
        var entry = OpLogWriter.CreateLocal(nodeId, op.Hlc > 0 ? op.Hlc : Clock.Next(), op.Kind, op.Collection, op.DocId, payload, now, timeProvider) with { Epoch = epoch };
        if (string.Equals(op.Kind, OpLogKinds.CollectionDrop, StringComparison.Ordinal))
        {
            ForgetCollectionEpoch(databaseKey, op.Collection);
            epochs.Known[op.Collection] = new CollectionEpoch(entry.Hlc, nodeId);
        }

        if (op.DocId is not { } docId)
        {
            return string.Equals(op.Kind, OpLogKinds.CollectionCreate, StringComparison.Ordinal)
                ? await OpLogWriter.AppendLocalSchemaAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false)
                : await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken, CompactStorageEnabled).ConfigureAwait(false);
        }

        var deleted = string.Equals(op.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);
        var version = await OpLogWriter.UpsertDocVersionAsync(conn, tx, op.Collection, docId, entry.Hlc, nodeId, deleted, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            int => await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken, CompactStorageEnabled).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private async ValueTask<SqliteOpenOutcome> BootstrapReplicationAsync(SqliteConnection conn, PendingAdmission admission, CancellationToken cancellationToken)
    {
        var isPlatform = IsPlatformDatabaseKey(admission.DatabaseKey);
        var schemaSql = isPlatform
            ? $"{ReplicationSchema.BootstrapSql}\n{ReplicationSchema.PlatformBootstrapSql}"
            : ReplicationSchema.BootstrapSql;
        var boot = await SqliteAdapter.ExecuteAsync(conn, transaction: null, schemaSql, [], cancellationToken).ConfigureAwait(false);
        return boot switch
        {
            int => await MigrateOpLogAsync(conn, admission, isPlatform, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private async ValueTask<SqliteOpenOutcome> MigrateOpLogAsync(SqliteConnection conn, PendingAdmission admission, bool isPlatform, CancellationToken cancellationToken)
    {
        var migrated = await RunMigrationsAsync(conn, isPlatform, cancellationToken).ConfigureAwait(false)
            ?? await RepairSetNullIndexesAsync(conn, cancellationToken).ConfigureAwait(false)
            ?? await OwnQueueLinesAsync(conn, cancellationToken).ConfigureAwait(false);
        return migrated is { } failure
            ? await DisposeAndFailAsync(conn, new SqliteStorageFailure(failure.Detail)).ConfigureAwait(false)
            : await SeedClockAsync(conn, admission, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<SqliteOpenOutcome> SeedClockAsync(SqliteConnection conn, PendingAdmission admission, CancellationToken cancellationToken)
    {
        var maxHlc = await SqliteAdapter.ScalarAsync(conn, transaction: null, ReplicationSchema.MaxHlcSql, [], cancellationToken).ConfigureAwait(false);
        return maxHlc switch
        {
            SqliteScalarValue { Value: long hlc } => await SeedClockAndAdmitAsync(conn, admission, hlc, cancellationToken).ConfigureAwait(false),
            SqliteScalarValue => await DisposeAndFailAsync(conn, new SqliteStorageFailure("Op log HLC watermark is not an integer.")).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private async ValueTask<SqliteOpenOutcome> SeedClockAndAdmitAsync(SqliteConnection conn, PendingAdmission admission, long maxHlc, CancellationToken cancellationToken)
    {
        Clock.SeedFrom(maxHlc);
        return await AdmitHotAsync(conn, admission, cancellationToken).ConfigureAwait(false);
    }
}
