using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly union PeerCursorPruneOutcome(int, StorageFailure);

public sealed partial class DocumentEngine
{
    private const string OpLogStatsSql =
        "SELECT COALESCE((SELECT MAX(seq) FROM _ts_oplog), 0), COALESCE((SELECT MAX(hlc) FROM _ts_oplog), 0);";

    private const string ImportedForgottenDeleteSql =
        "SELECT epoch_hlc, epoch_origin FROM _ts_oplog WHERE epoch_hlc > 0 AND NOT EXISTS (SELECT 1 FROM _ts_oplog o WHERE o.hlc <= _ts_oplog.epoch_hlc AND o.superseded = 0) ORDER BY epoch_hlc DESC, epoch_origin DESC LIMIT 1;";

    private static async ValueTask<PeerCursorOutcome> RunGetPeerCursorAsync(
        SqliteConnection conn,
        string peerNode,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await ReadPeerCursorAsync(conn, peerNode, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ValueTask<PeerCursorOutcome> ReadPeerCursorAsync(
        SqliteConnection conn,
        string peerNode,
        CancellationToken cancellationToken) =>
        ReadPeerCursorAsync(conn, transaction: null, peerNode, cancellationToken);

    private static async ValueTask<PeerCursorOutcome> ReadPeerCursorAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        string peerNode,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            transaction,
            PeerCursorSql,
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
                OpLogStats s => await ReadSummaryAsync(conn, null, databaseKey, s, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
        }
    }

    private static async ValueTask<DatabaseSummaryOutcome> RunGetHeldSummaryAsync(
        SqliteConnection conn,
        string databaseKey,
        bool withOrigins,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction(deferred: true);
            var stats = await ReadOpLogStatsAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var summary = stats switch
            {
                OpLogStats s => await ReadSummaryAsync(conn, tx, databaseKey, s, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
            DatabaseSummaryOutcome outcome = summary switch
            {
                DatabaseReplicationSummary found when !withOrigins => found,
                DatabaseReplicationSummary found => await WithOriginsAsync(conn, tx, found, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return outcome;
        }
    }

    private static async ValueTask<DatabaseSummaryOutcome> WithOriginsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DatabaseReplicationSummary summary,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            """
            SELECT origin_node, MAX(max_seq) FROM (
                SELECT origin_node, max_seq FROM _ts_origin_watermarks
                UNION ALL
                SELECT origin_node, MAX(seq) AS max_seq FROM _ts_oplog GROUP BY origin_node
            ) GROUP BY origin_node;
            """,
            [],
            static reader => (Origin: reader.GetString(0), Seq: reader.GetInt64(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<(string Origin, long Seq)> found => summary with { Origins = found.ToDictionary(static row => row.Origin, static row => row.Seq, StringComparer.Ordinal) },
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DatabaseSummaryOutcome> ReadSummaryAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string databaseKey,
        OpLogStats stats,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT peer_node, last_seq, updated_at FROM _ts_peer_cursors ORDER BY peer_node ASC;",
            [],
            static reader => new PeerCursor(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<PeerCursor> cursors => await WithRestoreEpochAsync(conn, tx, new DatabaseReplicationSummary(databaseKey, stats.LastSeq, stats.MaxHlc, cursors), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DatabaseSummaryOutcome> WithRestoreEpochAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        DatabaseReplicationSummary summary,
        CancellationToken cancellationToken)
    {
        var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        return epoch switch
        {
            long value => summary with { RestoreEpoch = value },
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<PeerCursorOutcome> RunGetOriginMaxHlcAsync(
        SqliteConnection conn,
        string originNode,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT MAX(
                    COALESCE((SELECT max_hlc FROM _ts_origin_watermarks WHERE origin_node = @origin LIMIT 1), 0),
                    COALESCE((SELECT MAX(hlc) FROM _ts_oplog WHERE origin_node = @origin), 0)
                );
                """,
                [("@origin", originNode)],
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

    private async ValueTask<CheckWatermarkOutcome> RunHasReachedBookmarkAsync(
        SqliteConnection conn,
        string databaseKey,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            if (!string.Equals(bookmark.OriginNode, nodeId, StringComparison.Ordinal) && (bookmark.Hlc > 0 || bookmark.Seq > 0))
            {
                return await CheckRemoteBookmarkAsync(conn, databaseKey, bookmark, cancellationToken).ConfigureAwait(false);
            }

            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT MAX(
                    COALESCE((SELECT max_seq FROM _ts_origin_watermarks WHERE origin_node = @origin LIMIT 1), 0),
                    COALESCE((SELECT MAX(seq) FROM _ts_oplog WHERE origin_node = @origin), 0)),
                       MAX(
                    COALESCE((SELECT max_hlc FROM _ts_origin_watermarks WHERE origin_node = @origin LIMIT 1), 0),
                    COALESCE((SELECT MAX(hlc) FROM _ts_oplog WHERE origin_node = @origin), 0));
                """,
                [("@origin", bookmark.OriginNode)],
                static reader => new OpLogStats(reader.GetInt64(0), reader.GetInt64(1)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<OpLogStats> found when found.Count > 0 && (found[0].LastSeq > 0 || found[0].MaxHlc > 0) => CacheAndCheckWatermark(databaseKey, bookmark, found[0]),
                IReadOnlyList<OpLogStats> => false,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<CheckWatermarkOutcome> CheckRemoteBookmarkAsync(
        SqliteConnection conn,
        string databaseKey,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            """
            SELECT CASE WHEN @hlc > 0 THEN
                EXISTS (SELECT 1 FROM _ts_oplog WHERE origin_node = @origin AND hlc = @hlc)
                OR EXISTS (SELECT 1 FROM _ts_superseded_bookmarks WHERE origin_node = @origin AND hlc = @hlc)
                OR EXISTS (SELECT 1 FROM _ts_origin_watermarks WHERE origin_node = @origin AND max_hlc = @hlc)
                OR (@hlc < COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @prunedKey), 0)
                    AND EXISTS (SELECT 1 FROM _ts_origin_watermarks WHERE origin_node = @origin AND max_hlc > @hlc)
                    AND EXISTS (SELECT 1 FROM _ts_peer_cursors WHERE peer_node = @origin AND last_seq >= @seq)
                    AND NOT EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE origin_node = @origin AND hlc = @hlc)
                    AND NOT EXISTS (SELECT 1 FROM _ts_dead_letters WHERE origin_node = @origin AND hlc = @hlc))
            ELSE
                EXISTS (SELECT 1 FROM _ts_peer_cursors WHERE peer_node = @origin AND last_seq >= @seq)
                AND NOT EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE source_peer = @origin AND source_seq = @seq)
                AND NOT EXISTS (SELECT 1 FROM _ts_dead_letters WHERE source_peer = @origin AND source_seq = @seq)
            END;
            """,
            [("@origin", bookmark.OriginNode), ("@hlc", bookmark.Hlc), ("@seq", bookmark.Seq), ("@prunedKey", BookmarksPrunedBelowMetaKey)],
            static reader => reader.GetBoolean(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<bool> found => RememberRemoteResult(databaseKey, bookmark, found.Count > 0 && found[0]),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private bool RememberRemoteResult(string databaseKey, CausalBookmark bookmark, bool reached)
    {
        if (reached && bookmark.Hlc > 0)
        {
            _hot.Peek(databaseKey)?.RememberConfirmedRemoteBookmark(bookmark.OriginNode, bookmark.Hlc);
        }

        return reached;
    }

    private bool CacheAndCheckWatermark(string databaseKey, CausalBookmark bookmark, OpLogStats watermark)
    {
        _hot.Peek(databaseKey)?.UpdateOriginWatermark(bookmark.OriginNode, watermark.LastSeq, watermark.MaxHlc);
        return HasReached(bookmark, watermark);
    }

    private bool HasReached(CausalBookmark bookmark, OpLogStats watermark) =>
        string.Equals(bookmark.OriginNode, nodeId, StringComparison.Ordinal)
            ? watermark.LastSeq >= bookmark.Seq && watermark.MaxHlc >= bookmark.Hlc
            : bookmark.Hlc > 0 ? watermark.MaxHlc == bookmark.Hlc : bookmark.Seq == 0;

    private async ValueTask<ExportSnapshotOutcome> ExportSnapshotAsync(
        string databaseKey,
        string destinationFilePath,
        bool durable,
        string? scrubSql,
        Func<SafeFileHandle, long, CancellationToken, ValueTask>? paced,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        var openOutcome = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseNotLocal => new SnapshotNotFound(databaseKey),
            SqliteConnection conn => await RunExportSnapshotAsync(conn, destinationFilePath, durable, scrubSql, paced, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<ExportSnapshotOutcome> RunExportSnapshotAsync(
        SqliteConnection conn,
        string destinationFilePath,
        bool durable,
        string? scrubSql,
        Func<SafeFileHandle, long, CancellationToken, ValueTask>? paced,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction(deferred: true);
            var stats = await ReadOpLogStatsAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            ExportSnapshotOutcome outcome = stats switch
            {
                OpLogStats s => epoch switch
                {
                    long restoreEpoch => await BackupSnapshotAsync(conn, destinationFilePath, s, restoreEpoch, durable, scrubSql, paced, cancellationToken).ConfigureAwait(false),
                    StorageFailure f => f,
                },
                StorageFailure f => f,
            };
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return outcome;
        }
    }

    private async ValueTask<ExportSnapshotOutcome> BackupSnapshotAsync(
        SqliteConnection conn,
        string destinationFilePath,
        OpLogStats stats,
        long restoreEpoch,
        bool durable,
        string? scrubSql,
        Func<SafeFileHandle, long, CancellationToken, ValueTask>? paced,
        CancellationToken cancellationToken)
    {
        var backup = await SqliteAdapter.BackupSteppedAsync(conn, destinationFilePath, timeProvider, durable, scrubSql, paced, cancellationToken).ConfigureAwait(false);
        return backup switch
        {
            SqliteBackupCompleted done => new SnapshotExported(done.FilePath, done.SizeBytes, stats.LastSeq, stats.MaxHlc, restoreEpoch),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<SqliteStorageFailure?> PrepareImportTargetAsync(
        SqliteConnection conn,
        string? sourcePeerNode,
        CancellationToken cancellationToken)
    {
        if (await PrepareSnapshotSchemaAsync(conn, cancellationToken).ConfigureAwait(false) is { } schemaFailure)
        {
            return schemaFailure;
        }

        var cleared = await SqliteAdapter.ExecuteAsync(
            conn,
            transaction: null,
            """
            DELETE FROM _ts_peer_cursors WHERE peer_node = @self;
            DELETE FROM _ts_local_consumers;
            INSERT INTO _ts_meta (key, value) SELECT 'log_read:' || @source, value FROM _ts_meta WHERE key = 'log_life' AND @source <> '' ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            DELETE FROM _ts_meta WHERE key IN ('log_life', 'log_read:' || @self);
            """,
            [("@self", nodeId), ("@source", sourcePeerNode ?? string.Empty)],
            cancellationToken).ConfigureAwait(false);
        if (MapReplicationWriteFailure(cleared) is { } clearFailure)
        {
            return new SqliteStorageFailure(clearFailure.Detail);
        }

        if (string.IsNullOrEmpty(sourcePeerNode))
        {
            return null;
        }

        var last = await SqliteAdapter.ScalarAsync(
            conn, null, "SELECT COALESCE(MAX(seq), 0) FROM _ts_oplog;", [], cancellationToken).ConfigureAwait(false);
        if (MapScalarFailure(last) is { } readFailure)
        {
            return new SqliteStorageFailure(readFailure.Detail);
        }

        if (last is SqliteScalarValue { Value: long seq } && seq > 0
            && await AdvancePeerCursorAsync(conn, sourcePeerNode, seq, cancellationToken).ConfigureAwait(false) is { } cursorFailure)
        {
            return new SqliteStorageFailure(cursorFailure.Detail);
        }

        return null;
    }

    private async ValueTask<ImportSnapshotOutcome> FinishImportAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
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
            if (await RecordImportedForgottenDeleteAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false) is { } borderFailure)
            {
                return borderFailure;
            }

            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => CompleteImport(databaseKey, s),
                StorageFailure f => f,
            };
        }
    }

    private async ValueTask<StorageFailure?> RecordImportedForgottenDeleteAsync(
        SqliteConnection conn,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return null;
        }

        var read = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            ImportedForgottenDeleteSql,
            [],
            static reader => new CollectionEpoch(reader.GetInt64(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        if (read is not IReadOnlyList<CollectionEpoch> found)
        {
            return read switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<CollectionEpoch> => null,
            };
        }

        if (found.Count == 0)
        {
            return null;
        }

        var current = await ReadTombstoneHlcAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (current is StorageFailure readTombstoneFailure)
        {
            return readTombstoneFailure;
        }

        var currentTombstoneHlc = current switch
        {
            long hlc => hlc,
            StorageFailure => 0L,
        };
        var forgotten = found[0];
        if (forgotten.Hlc <= currentTombstoneHlc)
        {
            return null;
        }

        var recorded = await WithSystemConnectionAsync(
            async system => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                system,
                transaction: null,
                ReplicationSchema.UpsertTombstoneSql,
                [("@key", databaseKey), ("@hlc", forgotten.Hlc), ("@origin", forgotten.OriginNode), ("@at", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow()))],
                cancellationToken).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        if (recorded is { } failure)
        {
            return failure;
        }

        _hot.Peek(SystemDatabaseKey)?.UpsertTombstone(databaseKey, forgotten.Hlc, forgotten.OriginNode);
        BumpTombstoneEpoch(databaseKey);
        return null;
    }

    private SnapshotImported CompleteImport(string databaseKey, OpLogStats stats)
    {
        Clock.SeedFrom(stats.MaxHlc);
        RaiseDatabaseRestored(new DatabaseRestoredEvent(databaseKey, GetCachedRestoreEpoch(databaseKey), stats.LastSeq));
        return new SnapshotImported(databaseKey, stats.LastSeq, stats.MaxHlc);
    }

    private static ValueTask<OpLogStatsOutcome> ReadOpLogStatsAsync(SqliteConnection conn, CancellationToken cancellationToken) =>
        ReadOpLogStatsAsync(conn, null, cancellationToken);

    private static async ValueTask<OpLogStatsOutcome> ReadOpLogStatsAsync(SqliteConnection conn, SqliteTransaction? tx, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            OpLogStatsSql,
            [],
            static reader => new OpLogStats(reader.GetInt64(0), reader.GetInt64(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<OpLogStats> found when found.Count > 0 => found[0],
            IReadOnlyList<OpLogStats> => new OpLogStats(0, 0),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<PeerCursorPruneOutcome> PruneStalePeerCursorsAsync(
        string databaseKey,
        IReadOnlySet<string> activePeers,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activePeers);
        if (!Identifiers.IsValidDatabaseKey(databaseKey) || _hot.TryEnterReader(databaseKey) is not { } slot)
        {
            return 0;
        }

        var opened = await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        var stale = opened switch
        {
            SqliteConnection conn => await FindStalePeerCursorsAsync(conn, activePeers, cutoff, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        if (stale is not IReadOnlyList<string> peers)
        {
            return stale is StorageFailure failure ? failure : 0;
        }

        if (peers.Count == 0)
        {
            return 0;
        }

        return await DeletePeerCursorsAsync(databaseKey, peers, QueryCompiler.FormatTimestamp(cutoff), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<PeerCursorPruneOutcome> DeletePeerCursorAsync(
        string databaseKey,
        string peerNode,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(peerNode)
            || string.Equals(peerNode, nodeId, StringComparison.Ordinal)
            || !Identifiers.IsValidDatabaseKey(databaseKey)
            || !_hot.IsHot(databaseKey))
        {
            return ValueTask.FromResult<PeerCursorPruneOutcome>(0);
        }

        return DeletePeerCursorsAsync(databaseKey, [peerNode], QueryCompiler.FormatTimestamp(cutoff), cancellationToken);
    }

    private readonly union StalePeerListOutcome(IReadOnlyList<string>, StorageFailure);

    private async ValueTask<StalePeerListOutcome> FindStalePeerCursorsAsync(
        SqliteConnection conn,
        IReadOnlySet<string> activePeers,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT peer_node, updated_at FROM _ts_peer_cursors WHERE peer_node <> @self;",
                [("@self", nodeId)],
                static reader => (Peer: reader.GetString(0), UpdatedAt: reader.GetString(1)),
                cancellationToken).ConfigureAwait(false);
            if (rows is not IReadOnlyList<(string Peer, string UpdatedAt)> found)
            {
                return rows switch
                {
                    SqliteBusy b => StorageFailure.Busy(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                    IReadOnlyList<(string Peer, string UpdatedAt)> => Array.Empty<string>(),
                };
            }

            List<string>? stale = null;
            for (var i = 0; i < found.Count; i++)
            {
                var (peer, updatedAt) = found[i];
                if (!activePeers.Contains(peer) && QueryCompiler.ParseTimestamp(updatedAt) < cutoff)
                {
                    (stale ??= []).Add(peer);
                }
            }

            return stale ?? (IReadOnlyList<string>)[];
        }
    }

    private async ValueTask<PeerCursorPruneOutcome> DeletePeerCursorsAsync(
        string databaseKey,
        IReadOnlyList<string> peers,
        string cutoff,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!_hot.IsHot(databaseKey))
        {
            return 0;
        }

        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => 0,
            };
        }

        await using (conn)
        {
            await using var tx = conn.BeginTransaction();
            var removed = 0;
            for (var i = 0; i < peers.Count; i++)
            {
                var deleted = await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    "DELETE FROM _ts_peer_cursors WHERE peer_node = @peer AND updated_at < @cutoff;",
                    [("@peer", peers[i]), ("@cutoff", cutoff)],
                    cancellationToken).ConfigureAwait(false);
                if (deleted is int count)
                {
                    removed += count;
                    continue;
                }

                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return MapReplicationWriteFailure(deleted) ?? new StorageFailure("Peer cursor prune failed.");
            }

            var committed = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            return MapReplicationWriteFailure(committed) is { } failure ? failure : removed;
        }
    }

    private static StorageFailure? MapReplicationWriteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
