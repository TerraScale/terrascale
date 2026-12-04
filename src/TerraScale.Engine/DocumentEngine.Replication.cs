using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public string NodeId => nodeId;

    public HybridLogicalClock Clock { get; } = new(timeProvider);

    public async ValueTask<ReadOpLogOutcome> ReadOpLogSinceAsync(
        string databaseKey,
        long afterSeq,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || !File.Exists(DatabasePath(databaseKey)))
        {
            return Array.Empty<OpLogEntry>();
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadOpLogAsync(conn, afterSeq, limit, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<ApplyRemoteOpOutcome> ApplyRemoteOpAsync(
        string databaseKey,
        OpLogEntry entry,
        CancellationToken cancellationToken = default)
    {
        var batch = await ApplyRemoteBatchAsync(databaseKey, [entry], cancellationToken: cancellationToken).ConfigureAwait(false);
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
        string? sourcePeerNode = null,
        PeerCursorAdvance cursorAdvance = PeerCursorAdvance.ToLastProcessed,
        IReadOnlyList<OpLogSkip>? skipped = null,
        CancellationToken cancellationToken = default)
    {
        var isSystem = string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal);
        PeerCursorOutcome tombstoneRead = isSystem ? 0L : await ReadTombstoneHlcAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var tombstoneFailure = tombstoneRead switch
        {
            long => (StorageFailure?)null,
            StorageFailure f => f,
        };
        if (tombstoneFailure is { } readFailure)
        {
            return readFailure;
        }

        var tombstoneHlc = tombstoneRead switch
        {
            long hlc => hlc,
            StorageFailure => 0L,
        };
        if (tombstoneHlc > 0 && AllTombstoned(entries, tombstoneHlc) && !File.Exists(DatabasePath(databaseKey)))
        {
            return TombstonedResult(entries, tombstoneHlc);
        }

        var outcome = await ApplyRemoteBatchGatedAsync(databaseKey, entries, sourcePeerNode, cursorAdvance, skipped ?? [], tombstoneHlc, cancellationToken).ConfigureAwait(false);
        var applied = outcome switch
        {
            ApplyRemoteBatchResult result => result.AppliedEntries,
            ApplyRemoteBatchPartial partial => partial.Applied.AppliedEntries,
            StorageFailure => [],
        };
        if (isSystem && applied.Count > 0)
        {
            await ApplyRemoteDatabaseDeletesAsync(applied, cancellationToken).ConfigureAwait(false);
        }

        return outcome;
    }

    private async ValueTask<ApplyRemoteBatchOutcome> ApplyRemoteBatchGatedAsync(
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip> skipped,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        ApplyRemoteBatchOutcome outcome = openOutcome switch
        {
            SqliteConnection conn => await RunApplyRemoteBatchAsync(conn, entries, sourcePeerNode, cursorAdvance, skipped, tombstoneHlc, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        RaiseRemoteApplied(databaseKey, outcome switch
        {
            ApplyRemoteBatchResult result => result.AppliedEntries,
            ApplyRemoteBatchPartial partial => partial.Applied.AppliedEntries,
            StorageFailure => [],
        });
        return outcome;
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
        var tally = new RemoteBatchTally();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { } entry)
            {
                tally.Record(entry, new RemoteOpSuperseded(entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete));
            }
        }

        return tally.ToResult();
    }

    public async ValueTask<ReadOpLogSkipsOutcome> ReadForeignOpsAsync(
        string databaseKey,
        long afterSeq,
        long uptoSeq,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || uptoSeq <= afterSeq || !File.Exists(DatabasePath(databaseKey)))
        {
            return Array.Empty<OpLogSkip>();
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadForeignOpsAsync(conn, afterSeq, uptoSeq, limit, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<PeerCursorOutcome> GetPeerCursorAsync(
        string databaseKey,
        string peerNode,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(DatabasePath(databaseKey)))
        {
            return 0L;
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunGetPeerCursorAsync(conn, peerNode, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<DatabaseSummaryOutcome> GetReplicationSummaryAsync(
        string databaseKey,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(DatabasePath(databaseKey)))
        {
            return new DatabaseReplicationSummary(databaseKey, 0, 0, []);
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunGetSummaryAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<PeerCursorOutcome> GetOriginMaxHlcAsync(
        string databaseKey,
        string originNode,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(DatabasePath(databaseKey)))
        {
            return 0L;
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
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
        if (!File.Exists(DatabasePath(databaseKey)))
        {
            return false;
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunHasReachedBookmarkAsync(conn, bookmark, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<ExportSnapshotOutcome> ExportSnapshotAsync(
        string databaseKey,
        string destinationFilePath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(DatabasePath(databaseKey)))
        {
            return new SnapshotNotFound(databaseKey);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunExportSnapshotAsync(conn, destinationFilePath, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<ImportSnapshotOutcome> ImportSnapshotAsync(
        string databaseKey,
        string sourceSnapshotPath,
        string? sourcePeerNode = null,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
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
        if (!File.Exists(DatabasePath(databaseKey)))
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

    private static async ValueTask<PeerCursorOutcome> RunReadLocalLastSeqAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => s.LastSeq,
                StorageFailure f => f,
            };
        }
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
            ForgetHot(databaseKey);
            if (EnsureParentDirectory(targetPath) is { } directoryFailure)
            {
                return new StorageFailure(directoryFailure.Detail);
            }

            restored = await SqliteAdapter.RestoreFromFileAsync(sourceSnapshotPath, targetPath, cancellationToken).ConfigureAwait(false);
            ForgetHot(databaseKey);
        }
        finally
        {
            EndExclusive(exclusive);
        }

        return restored switch
        {
            SqliteRestoreCompleted => await FinishImportAsync(databaseKey, sourcePeerNode, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private readonly record struct PendingOp(string Kind, string Collection, string? DocId, string Payload);

    private readonly record struct OpLogStats(long LastSeq, long MaxHlc);

    private readonly union OpLogStatsOutcome(OpLogStats, StorageFailure);

    private static PendingOp DocumentWriteOp(string kind, string collection, StoredDocument doc) =>
        new(
            kind,
            collection,
            doc.Id,
            EngineJson.SerializeDocumentSnapshot(new DocumentSnapshotPayload(
                doc.Id,
                QueryCompiler.FormatTimestamp(doc.CreatedAt),
                QueryCompiler.FormatTimestamp(doc.UpdatedAt),
                doc.Data)));

    private static PendingOp DocumentDeleteOp(string collection, string id) =>
        new(OpLogKinds.DocumentDelete, collection, id, EngineJson.SerializeDocumentDelete(new DocumentDeletePayload(id)));

    private async ValueTask<SqliteWriteOutcome> CommitWithOpLogAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        IReadOnlyList<PendingOp> ops,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var entries = new List<OpLogEntry>(ops.Count);
        for (var i = 0; i < ops.Count; i++)
        {
            var recorded = await RecordLocalOpAsync(conn, tx, ops[i], now, cancellationToken).ConfigureAwait(false);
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

        var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int rows => RaiseLocalCommit(databaseKey, entries, rows),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private async ValueTask<OpLogAppendOutcome> RecordLocalOpAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        PendingOp op,
        string now,
        CancellationToken cancellationToken)
    {
        var entry = OpLogWriter.CreateLocal(nodeId, Clock.Next(), op.Kind, op.Collection, op.DocId, op.Payload, now);
        if (op.DocId is not { } docId)
        {
            return await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        var deleted = string.Equals(op.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);
        var version = await OpLogWriter.UpsertDocVersionAsync(conn, tx, op.Collection, docId, entry.Hlc, nodeId, deleted, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            int => await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static SqliteWriteOutcome? CollectEntry(List<OpLogEntry> entries, OpLogEntry entry)
    {
        entries.Add(entry);
        return null;
    }

    private async ValueTask<SqliteOpenOutcome> BootstrapReplicationAsync(SqliteConnection conn, PendingAdmission admission, CancellationToken cancellationToken)
    {
        var boot = await SqliteAdapter.ExecuteAsync(conn, transaction: null, ReplicationSchema.BootstrapSql, [], cancellationToken).ConfigureAwait(false);
        return boot switch
        {
            int => await MigrateOpLogAsync(conn, admission, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private async ValueTask<SqliteOpenOutcome> MigrateOpLogAsync(SqliteConnection conn, PendingAdmission admission, CancellationToken cancellationToken)
    {
        var present = await SqliteAdapter.ScalarAsync(conn, transaction: null, ReplicationSchema.SupersededColumnCountSql, [], cancellationToken).ConfigureAwait(false);
        return present switch
        {
            SqliteScalarValue { Value: long count } when count > 0 => await SeedClockAsync(conn, admission, cancellationToken).ConfigureAwait(false),
            SqliteScalarValue => await AddSupersededColumnAsync(conn, admission, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private async ValueTask<SqliteOpenOutcome> AddSupersededColumnAsync(SqliteConnection conn, PendingAdmission admission, CancellationToken cancellationToken)
    {
        var altered = await SqliteAdapter.ExecuteAsync(conn, transaction: null, ReplicationSchema.AddSupersededColumnSql, [], cancellationToken).ConfigureAwait(false);
        return altered switch
        {
            int => await SeedClockAsync(conn, admission, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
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

    private static ValueTask<ReadOpLogOutcome> RunReadOpLogAsync(
        SqliteConnection conn,
        long afterSeq,
        int limit,
        CancellationToken cancellationToken) =>
        RunReadOpLogQueryAsync(
            conn,
            """
            SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at
            FROM _ts_oplog
            WHERE seq > @after
            ORDER BY seq ASC
            LIMIT @limit;
            """,
            [("@after", afterSeq), ("@limit", limit)],
            cancellationToken);
}
