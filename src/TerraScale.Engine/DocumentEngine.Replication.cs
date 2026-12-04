using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private Action<CommittedOpBatch>? _onLocalCommit;

    public string NodeId => nodeId;

    public HybridLogicalClock Clock { get; } = new(timeProvider);

    public void SetOnLocalCommit(Action<CommittedOpBatch>? listener) =>
        Volatile.Write(ref _onLocalCommit, listener);

    public IReadOnlyList<string> ListDatabaseKeys()
    {
        if (!Directory.Exists(_dbsDirectory))
        {
            return [];
        }

        var keys = new List<string>();
        foreach (var path in Directory.EnumerateFiles(_dbsDirectory, "*.db", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetExtension(path), ".db", StringComparison.Ordinal))
            {
                keys.Add(Path.GetFileNameWithoutExtension(path));
            }
        }
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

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
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunApplyRemoteOpAsync(conn, entry, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<ApplyRemoteBatchOutcome> ApplyRemoteBatchAsync(
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        string? sourcePeerNode = null,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunApplyRemoteBatchAsync(conn, entries, sourcePeerNode, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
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

        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunExportSnapshotAsync(conn, destinationFilePath, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<ImportSnapshotOutcome> ImportSnapshotAsync(
        string databaseKey,
        string sourceSnapshotPath,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var restored = await SqliteAdapter.RestoreFromFileAsync(sourceSnapshotPath, DatabasePath(databaseKey), cancellationToken).ConfigureAwait(false);
            return restored switch
            {
                SqliteRestoreCompleted => await FinishImportAsync(databaseKey, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    private readonly record struct PendingOp(string Kind, string Collection, string? DocId, string Payload);

    private readonly record struct OpLogStats(long LastSeq, long MaxHlc);

    private readonly union OpLogStatsOutcome(OpLogStats, StorageFailure);

    private enum BatchStep
    {
        Continue,
        Stop,
    }

    private sealed class RemoteBatchTally
    {
        private readonly List<OpLogEntry> _appliedEntries = [];

        public int AppliedCount { get; private set; }

        public int DuplicateCount { get; private set; }

        public int SupersededCount { get; private set; }

        public int DeferredCount { get; private set; }

        public long LastProcessedSourceSeq { get; private set; }

        public StorageFailure? Failure { get; private set; }

        public BatchStep Record(OpLogEntry entry, ApplyRemoteOpOutcome outcome) => outcome switch
        {
            RemoteOpApplied applied => Applied(entry, applied),
            RemoteOpDuplicate => Duplicate(entry),
            RemoteOpSuperseded => Superseded(entry),
            RemoteOpDeferred => Deferred(),
            RemoteOpInvalid => Invalid(entry),
            StorageFailure failure => Failed(failure),
        };

        public ApplyRemoteBatchResult ToResult() => new(
            AppliedCount,
            DuplicateCount,
            SupersededCount,
            DeferredCount,
            LastProcessedSourceSeq,
            _appliedEntries);

        private BatchStep Applied(OpLogEntry entry, RemoteOpApplied applied)
        {
            AppliedCount++;
            LastProcessedSourceSeq = entry.Seq;
            _appliedEntries.Add(entry with { Seq = applied.LocalSeq });
            return BatchStep.Continue;
        }

        private BatchStep Duplicate(OpLogEntry entry)
        {
            DuplicateCount++;
            LastProcessedSourceSeq = entry.Seq;
            return BatchStep.Continue;
        }

        private BatchStep Superseded(OpLogEntry entry)
        {
            SupersededCount++;
            LastProcessedSourceSeq = entry.Seq;
            return BatchStep.Continue;
        }

        private BatchStep Deferred()
        {
            DeferredCount++;
            return BatchStep.Stop;
        }

        private BatchStep Invalid(OpLogEntry entry)
        {
            LastProcessedSourceSeq = entry.Seq;
            return BatchStep.Continue;
        }

        private BatchStep Failed(StorageFailure failure)
        {
            Failure = failure;
            return BatchStep.Stop;
        }
    }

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
            int rows => NotifyLocalCommit(databaseKey, entries, rows),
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

    private SqliteWriteOutcome NotifyLocalCommit(string databaseKey, List<OpLogEntry> entries, int rows)
    {
        if (entries.Count > 0 && Volatile.Read(ref _onLocalCommit) is { } listener)
        {
            listener(new CommittedOpBatch(databaseKey, entries));
        }
        return rows;
    }

    private async ValueTask<SqliteOpenOutcome> BootstrapReplicationAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var boot = await SqliteAdapter.ExecuteAsync(conn, transaction: null, ReplicationSchema.BootstrapSql, [], cancellationToken).ConfigureAwait(false);
        return boot switch
        {
            int => await SeedClockAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private async ValueTask<SqliteOpenOutcome> SeedClockAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var maxHlc = await SqliteAdapter.ScalarAsync(conn, transaction: null, ReplicationSchema.MaxHlcSql, [], cancellationToken).ConfigureAwait(false);
        return maxHlc switch
        {
            SqliteScalarValue { Value: long hlc } => SeedClock(conn, hlc),
            SqliteScalarValue => await DisposeAndFailAsync(conn, new SqliteStorageFailure("Op log HLC watermark is not an integer.")).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private SqliteOpenOutcome SeedClock(SqliteConnection conn, long maxHlc)
    {
        Clock.SeedFrom(maxHlc);
        return conn;
    }

    private static async ValueTask<ReadOpLogOutcome> RunReadOpLogAsync(
        SqliteConnection conn,
        long afterSeq,
        int limit,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at
                FROM _ts_oplog
                WHERE seq > @after
                ORDER BY seq ASC
                LIMIT @limit;
                """,
                [("@after", afterSeq), ("@limit", limit)],
                static reader => new OpLogEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<OpLogEntry> entries => (ReadOpLogOutcome)entries,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<ApplyRemoteOpOutcome> RunApplyRemoteOpAsync(
        SqliteConnection conn,
        OpLogEntry entry,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await ApplyRemoteEntryAsync(conn, entry, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<ApplyRemoteBatchOutcome> RunApplyRemoteBatchAsync(
        SqliteConnection conn,
        IReadOnlyList<OpLogEntry> entries,
        string? sourcePeerNode,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var tally = new RemoteBatchTally();
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var outcome = await ApplyRemoteEntryAsync(conn, entry, cancellationToken).ConfigureAwait(false);
                if (tally.Record(entry, outcome) == BatchStep.Stop)
                {
                    break;
                }
            }

            if (!string.IsNullOrEmpty(sourcePeerNode) && tally.LastProcessedSourceSeq > 0)
            {
                var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
                var cursor = await OpLogWriter.UpsertPeerCursorAsync(conn, sourcePeerNode, tally.LastProcessedSourceSeq, now, cancellationToken).ConfigureAwait(false);
                var cursorFailure = MapReplicationWriteFailure(cursor);
                if (cursorFailure is { } failedCursor)
                {
                    return failedCursor;
                }
            }

            return tally.Failure is { } failed ? failed : tally.ToResult();
        }
    }

    private async ValueTask<ApplyRemoteOpOutcome> ApplyRemoteEntryAsync(
        SqliteConnection conn,
        OpLogEntry entry,
        CancellationToken cancellationToken)
    {
        if (OpLogApplier.Validate(entry) is { } invalid)
        {
            return invalid;
        }

        Clock.Observe(entry.Hlc);
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        var staged = await OpLogApplier.StageAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        return staged switch
        {
            RemoteOpApplied => await CommitRemoteAsync(tx, staged, entry.OpId, cancellationToken).ConfigureAwait(false),
            RemoteOpSuperseded => await CommitRemoteAsync(tx, staged, entry.OpId, cancellationToken).ConfigureAwait(false),
            RemoteOpDuplicate => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
            RemoteOpDeferred => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
            RemoteOpInvalid => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
            StorageFailure => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> CommitRemoteAsync(
        SqliteTransaction tx,
        ApplyRemoteOpOutcome staged,
        string opId,
        CancellationToken cancellationToken)
    {
        var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => staged,
            SqliteForeignKeyViolation fk => await RollbackRemoteAsync(tx, new RemoteOpDeferred(opId, fk.Detail)).ConfigureAwait(false),
            SqliteUniqueViolation u => await RollbackRemoteAsync(tx, new RemoteOpInvalid(opId, u.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await RollbackRemoteAsync(tx, new RemoteOpInvalid(opId, c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await RollbackRemoteAsync(tx, new StorageFailure(b.Detail)).ConfigureAwait(false),
            SqliteStorageFailure f => await RollbackRemoteAsync(tx, new StorageFailure(f.Detail)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> RollbackRemoteAsync(SqliteTransaction tx, ApplyRemoteOpOutcome outcome)
    {
        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
        return outcome;
    }

    private static async ValueTask<PeerCursorOutcome> RunGetPeerCursorAsync(
        SqliteConnection conn,
        string peerNode,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT last_seq FROM _ts_peer_cursors WHERE peer_node = @peer LIMIT 1;",
                [("@peer", peerNode)],
                static reader => reader.GetInt64(0),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<long> found when found.Count > 0 => found[0],
                IReadOnlyList<long> => 0L,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private static async ValueTask<DatabaseSummaryOutcome> RunGetSummaryAsync(
        SqliteConnection conn,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => await ReadSummaryAsync(conn, databaseKey, s, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
        }
    }

    private static async ValueTask<DatabaseSummaryOutcome> ReadSummaryAsync(
        SqliteConnection conn,
        string databaseKey,
        OpLogStats stats,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            "SELECT peer_node, last_seq, updated_at FROM _ts_peer_cursors ORDER BY peer_node ASC;",
            [],
            static reader => new PeerCursor(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<PeerCursor> cursors => new DatabaseReplicationSummary(databaseKey, stats.LastSeq, stats.MaxHlc, cursors),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<CheckWatermarkOutcome> RunHasReachedBookmarkAsync(
        SqliteConnection conn,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT max_seq, max_hlc FROM _ts_origin_watermarks WHERE origin_node = @origin LIMIT 1;",
                [("@origin", bookmark.OriginNode)],
                static reader => new OpLogStats(reader.GetInt64(0), reader.GetInt64(1)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<OpLogStats> found when found.Count > 0 => HasReached(bookmark, found[0]),
                IReadOnlyList<OpLogStats> => false,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private bool HasReached(CausalBookmark bookmark, OpLogStats watermark) =>
        string.Equals(bookmark.OriginNode, nodeId, StringComparison.Ordinal)
            ? watermark.LastSeq >= bookmark.Seq && watermark.MaxHlc >= bookmark.Hlc
            : watermark.MaxHlc >= bookmark.Hlc;

    private static async ValueTask<ExportSnapshotOutcome> RunExportSnapshotAsync(
        SqliteConnection conn,
        string destinationFilePath,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => await BackupSnapshotAsync(conn, destinationFilePath, s, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
        }
    }

    private static async ValueTask<ExportSnapshotOutcome> BackupSnapshotAsync(
        SqliteConnection conn,
        string destinationFilePath,
        OpLogStats stats,
        CancellationToken cancellationToken)
    {
        var backup = await SqliteAdapter.BackupToFileAsync(conn, destinationFilePath, cancellationToken).ConfigureAwait(false);
        return backup switch
        {
            SqliteBackupCompleted done => new SnapshotExported(done.FilePath, done.SizeBytes, stats.LastSeq, stats.MaxHlc),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<ImportSnapshotOutcome> FinishImportAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunFinishImportAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<ImportSnapshotOutcome> RunFinishImportAsync(
        SqliteConnection conn,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var cleared = await SqliteAdapter.ExecuteAsync(
                conn,
                transaction: null,
                "DELETE FROM _ts_peer_cursors WHERE peer_node = @self;",
                [("@self", nodeId)],
                cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(cleared) is { } clearFailure)
            {
                return clearFailure;
            }

            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => CompleteImport(databaseKey, s),
                StorageFailure f => f,
            };
        }
    }

    private SnapshotImported CompleteImport(string databaseKey, OpLogStats stats)
    {
        Clock.SeedFrom(stats.MaxHlc);
        return new SnapshotImported(databaseKey, stats.LastSeq, stats.MaxHlc);
    }

    private static async ValueTask<OpLogStatsOutcome> ReadOpLogStatsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            ReplicationSchema.StatsSql,
            [],
            static reader => new OpLogStats(reader.GetInt64(0), reader.GetInt64(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<OpLogStats> found when found.Count > 0 => found[0],
            IReadOnlyList<OpLogStats> => new OpLogStats(0, 0),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static StorageFailure? MapReplicationWriteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
