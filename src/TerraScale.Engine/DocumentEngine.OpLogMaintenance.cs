using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record DatabaseNotLocal(string DatabaseKey);

public sealed record OpLogStart(string DatabaseKey, long AfterSeq, long RestoreEpoch);

public readonly union LocalOpLogBatchOutcome(OpLogBatch, DatabaseNotLocal, StorageFailure);

public readonly union LocalOpLogStartOutcome(OpLogStart, DatabaseNotLocal, StorageFailure);

public sealed partial class DocumentEngine
{
    private const int CompactBatchSize = 2000;

    private const int CompactMaxBatches = 500;

    private const int HlcLogicalBits = 16;

    private readonly union TombstoneCheckOutcome(bool, StorageFailure);

    private readonly union LocalOpenOutcome(SqliteConnection, DatabaseNotLocal, SqliteBusy, SqliteStorageFailure);

    public async ValueTask<LocalOpLogBatchOutcome> PullLocalOpLogBatchAsync(
        string databaseKey,
        long afterSeq,
        int limit,
        long maxPayloadBytes,
        CancellationToken cancellationToken = default)
    {
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunPullOpLogBatchAsync(conn, databaseKey, afterSeq, Math.Max(1, limit), maxPayloadBytes, cancellationToken).ConfigureAwait(false) switch
            {
                OpLogBatch batch => batch,
                StorageFailure failure => failure,
            },
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<LocalOpLogStartOutcome> FindOriginOpLogStartAsync(
        string databaseKey,
        string originNode,
        DateTimeOffset since,
        CancellationToken cancellationToken = default)
    {
        var minHlc = Math.Max(0, since.ToUnixTimeMilliseconds()) << HlcLogicalBits;
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunFindOriginStartAsync(conn, databaseKey, originNode, minHlc, cancellationToken).ConfigureAwait(false),
            DatabaseNotLocal notLocal => notLocal,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<LocalOpenOutcome> OpenLocalAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return InvalidDatabaseKey(databaseKey);
        }

        if (_hot.TryEnterReader(databaseKey) is { } slot)
        {
            return await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false) switch
            {
                SqliteConnection conn => conn,
                SqliteBusy b => b,
                SqliteStorageFailure f => f,
            };
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!DatabaseExists(databaseKey))
        {
            return new DatabaseNotLocal(databaseKey);
        }

        return await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false) switch
        {
            SqliteConnection conn => conn,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<LocalOpLogStartOutcome> RunFindOriginStartAsync(
        SqliteConnection conn,
        string databaseKey,
        string originNode,
        long minHlc,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction(deferred: true);
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                """
                SELECT (SELECT MIN(seq) FROM _ts_oplog WHERE origin_node = @origin AND hlc >= @hlc),
                       (SELECT COALESCE(MAX(seq), 0) FROM _ts_oplog);
                """,
                [("@origin", originNode), ("@hlc", minHlc)],
                static reader => reader.IsDBNull(0) ? reader.GetInt64(1) : reader.GetInt64(0) - 1,
                cancellationToken).ConfigureAwait(false);
            var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<long> found when found.Count > 0 => epoch switch
                {
                    long restoreEpoch => new OpLogStart(databaseKey, found[0], restoreEpoch),
                    StorageFailure failure => failure,
                },
                IReadOnlyList<long> => new StorageFailure($"Op log of '{databaseKey}' returned no start position."),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    public async ValueTask<PullOpLogBatchOutcome> PullOpLogBatchAsync(
        string databaseKey,
        long afterSeq,
        int limit,
        long maxPayloadBytes,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        if (limit <= 0 || !DatabaseExists(databaseKey))
        {
            return new OpLogBatch(databaseKey, [], false, 0, 0, 0, 0);
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunPullOpLogBatchAsync(conn, databaseKey, afterSeq, limit, maxPayloadBytes, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<CompactOpLogOutcome> CompactOpLogAsync(
        string databaseKey,
        long minPeerSeq,
        DateTimeOffset retentionCutoff,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        if (minPeerSeq <= 0 || !DatabaseExists(databaseKey))
        {
            return new OpLogCompacted(databaseKey, 0);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunCompactOpLogAsync(conn, databaseKey, minPeerSeq, QueryCompiler.FormatTimestamp(retentionCutoff), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<PullOpLogBatchOutcome> RunPullOpLogBatchAsync(
        SqliteConnection conn,
        string databaseKey,
        long afterSeq,
        int limit,
        long maxPayloadBytes,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            await using var tx = conn.BeginTransaction(deferred: true);
            var outcome = await ReadPullBatchAsync(conn, tx, databaseKey, afterSeq, limit, maxPayloadBytes, cancellationToken).ConfigureAwait(false);
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return outcome;
        }
    }

    private async ValueTask<PullOpLogBatchOutcome> ReadPullBatchAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        long afterSeq,
        int limit,
        long maxPayloadBytes,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            """
            SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin
            FROM (
                SELECT *, SUM(bytes) OVER (ORDER BY seq ROWS UNBOUNDED PRECEDING) - bytes AS bytes_before
                FROM (
                    SELECT seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin, LENGTH(CAST(payload AS BLOB)) AS bytes
                    FROM _ts_oplog
                    WHERE seq > @after
                    ORDER BY seq ASC
                    LIMIT @limit))
            WHERE bytes_before < @maxBytes
            ORDER BY seq ASC;
            """,
            [("@after", afterSeq), ("@limit", limit), ("@maxBytes", maxPayloadBytes)],
            static reader => OpLogApplier.ReadStoredEntry(reader),
            cancellationToken).ConfigureAwait(false);
        var readFailure = rows switch
        {
            IReadOnlyList<OpLogEntry> => (StorageFailure?)null,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        if (readFailure is { } failed)
        {
            return failed;
        }

        var entries = rows switch
        {
            IReadOnlyList<OpLogEntry> found => found,
            SqliteBusy => Array.Empty<OpLogEntry>(),
            SqliteStorageFailure => Array.Empty<OpLogEntry>(),
        };

        var stats = await ReadOpLogStatsAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        var origin = await ReadOriginMaxHlcAsync(conn, tx, nodeId, cancellationToken).ConfigureAwait(false);
        var epoch = await ReadMetaLongAsync(conn, tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        return stats switch
        {
            StorageFailure f => f,
            OpLogStats s => origin switch
            {
                StorageFailure f => f,
                long originMax => epoch switch
                {
                    StorageFailure f => f,
                    long restoreEpoch => new OpLogBatch(
                        databaseKey,
                        entries,
                        entries.Count > 0 && entries[^1].Seq < s.LastSeq,
                        s.LastSeq,
                        s.MaxHlc,
                        originMax,
                        restoreEpoch),
                },
            },
        };
    }

    private static async ValueTask<PeerCursorOutcome> ReadOriginMaxHlcAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string originNode,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT max_hlc FROM _ts_origin_watermarks WHERE origin_node = @origin LIMIT 1;",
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

    private static async ValueTask<CompactOpLogOutcome> RunCompactOpLogAsync(
        SqliteConnection conn,
        string databaseKey,
        long minPeerSeq,
        string cutoff,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            long removed = 0;
            for (var batch = 0; batch < CompactMaxBatches; batch++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var deleted = await SqliteAdapter.ExecuteAsync(
                    conn,
                    transaction: null,
                    ReplicationSchema.CompactOpLogSql,
                    [
                        ("@minSeq", minPeerSeq),
                        ("@cutoff", cutoff),
                        ("@insert", OpLogKinds.DocumentInsert),
                        ("@update", OpLogKinds.DocumentUpdate),
                        ("@upsert", OpLogKinds.DocumentUpsert),
                        ("@delete", OpLogKinds.DocumentDelete),
                        ("@batch", CompactBatchSize),
                    ],
                    cancellationToken).ConfigureAwait(false);
                if (MapReplicationWriteFailure(deleted) is { } failure)
                {
                    return failure;
                }

                var count = deleted switch
                {
                    int rows => rows,
                    SqliteUniqueViolation => 0,
                    SqliteForeignKeyViolation => 0,
                    SqliteConstraintViolation => 0,
                    SqliteBusy => 0,
                    SqliteStorageFailure => 0,
                };
                removed += count;
                if (count < CompactBatchSize)
                {
                    break;
                }
            }

            await SqliteAdapter.ExecuteAsync(conn, transaction: null, "PRAGMA incremental_vacuum(4096);", [], cancellationToken).ConfigureAwait(false);
            return new OpLogCompacted(databaseKey, removed);
        }
    }

    private async ValueTask<TombstoneCheckOutcome> SnapshotPredatesTombstoneAsync(string databaseKey, string snapshotPath, CancellationToken cancellationToken)
    {
        if (string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            return false;
        }

        var tombstone = await ReadTombstoneHlcAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return tombstone switch
        {
            long hlc when hlc > 0 => await CompareSnapshotToTombstoneAsync(snapshotPath, hlc, cancellationToken).ConfigureAwait(false),
            long => false,
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<TombstoneCheckOutcome> CompareSnapshotToTombstoneAsync(string snapshotPath, long tombstoneHlc, CancellationToken cancellationToken)
    {
        var maxHlc = await SqliteAdapter.ReadSnapshotMaxHlcAsync(snapshotPath, cancellationToken).ConfigureAwait(false);
        return maxHlc switch
        {
            IReadOnlyList<long> found => found.Count == 0 || found[0] <= tombstoneHlc,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
