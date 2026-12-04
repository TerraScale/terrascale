using System.Diagnostics;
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
            var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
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
        PeerCursorAdvance cursorAdvance = PeerCursorAdvance.ToLastProcessed,
        IReadOnlyList<OpLogSkip>? skipped = null,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunApplyRemoteBatchAsync(conn, entries, sourcePeerNode, cursorAdvance, skipped ?? [], cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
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

        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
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
        string? sourcePeerNode = null,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var local = await ReadLocalLastSeqAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return local switch
            {
                0L => await RestoreSnapshotAsync(databaseKey, sourceSnapshotPath, sourcePeerNode, cancellationToken).ConfigureAwait(false),
                long lastSeq => new SnapshotImportRejected(databaseKey, lastSeq),
                StorageFailure f => f,
            };
        }
        finally
        {
            gate.Release();
        }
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
        _bootstrapped.TryRemove(databaseKey, out _);
        var restored = await SqliteAdapter.RestoreFromFileAsync(sourceSnapshotPath, DatabasePath(databaseKey), cancellationToken).ConfigureAwait(false);
        _bootstrapped.TryRemove(databaseKey, out _);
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

    private async ValueTask<SqliteOpenOutcome> BootstrapReplicationAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        var boot = await SqliteAdapter.ExecuteAsync(conn, transaction: null, ReplicationSchema.BootstrapSql, [], cancellationToken).ConfigureAwait(false);
        return boot switch
        {
            int => await SeedClockAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private async ValueTask<SqliteOpenOutcome> SeedClockAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        var maxHlc = await SqliteAdapter.ScalarAsync(conn, transaction: null, ReplicationSchema.MaxHlcSql, [], cancellationToken).ConfigureAwait(false);
        return maxHlc switch
        {
            SqliteScalarValue { Value: long hlc } => SeedClock(conn, databaseKey, hlc),
            SqliteScalarValue => await DisposeAndFailAsync(conn, new SqliteStorageFailure("Op log HLC watermark is not an integer.")).ConfigureAwait(false),
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private SqliteOpenOutcome SeedClock(SqliteConnection conn, string databaseKey, long maxHlc)
    {
        Clock.SeedFrom(maxHlc);
        _bootstrapped.TryAdd(databaseKey, 0);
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
}
