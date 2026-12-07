using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxParkedOps = 10_000;

    private const int MaxParkAttempts = 64;

    private const int ParkedRetryBatch = 256;

    private const int ParkedRetryPasses = 8;

    private const int MaxListedDeferredOps = 1000;

    private const string ParkDeferredSql = """
        INSERT INTO _ts_deferred_ops (op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, attempts, reason, first_deferred_at, last_attempt_at)
        SELECT @opId, @sourcePeer, @sourceSeq, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt, 0, @reason, @now, @now
        WHERE (SELECT COUNT(*) FROM _ts_deferred_ops) < @max
        ON CONFLICT(op_id) DO UPDATE SET attempts = attempts + 1, reason = excluded.reason, last_attempt_at = excluded.last_attempt_at;
        """;

    private readonly record struct ParkedOp(OpLogEntry Entry, int Attempts);

    public async ValueTask<ListDeferredOpsOutcome> ListDeferredOpsAsync(string databaseKey, int limit, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(databaseKey))
        {
            return Array.Empty<DeferredOpInfo>();
        }

        var opened = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ReadDeferredOpsAsync(conn, Math.Clamp(limit, 1, MaxListedDeferredOps), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ListDeferredOpsOutcome> ReadDeferredOpsAsync(SqliteConnection conn, int limit, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT op_id, origin_node, hlc, kind, collection, doc_id, attempts, reason, first_deferred_at
                FROM _ts_deferred_ops ORDER BY hlc ASC, origin_node ASC LIMIT @limit;
                """,
                [("@limit", limit)],
                static reader => new DeferredOpInfo(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt32(6),
                    reader.GetString(7),
                    reader.GetString(8)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<DeferredOpInfo> found => (ListDeferredOpsOutcome)found,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<SqliteWriteOutcome> ParkDeferredAsync(
        SqliteConnection conn,
        OpLogEntry entry,
        string? sourcePeerNode,
        RemoteOpDeferred deferred,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        return await SqliteAdapter.ExecuteAsync(
            conn,
            transaction: null,
            ParkDeferredSql,
            [
                ("@opId", entry.OpId),
                ("@sourcePeer", sourcePeerNode ?? string.Empty),
                ("@sourceSeq", entry.Seq),
                ("@origin", entry.OriginNode),
                ("@hlc", entry.Hlc),
                ("@kind", entry.Kind),
                ("@collection", entry.Collection),
                ("@docId", entry.DocId),
                ("@payload", entry.Payload),
                ("@createdAt", entry.CreatedAt),
                ("@reason", deferred.Reason ?? string.Empty),
                ("@now", now),
                ("@max", MaxParkedOps),
            ],
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StorageFailure?> RetryParkedOpsAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        for (var pass = 0; pass < ParkedRetryPasses; pass++)
        {
            var loaded = await LoadParkedAsync(conn, cancellationToken).ConfigureAwait(false);
            var parked = loaded switch
            {
                IReadOnlyList<ParkedOp> rows => rows,
                SqliteBusy => null,
                SqliteStorageFailure => null,
            };
            if (parked is null)
            {
                return loaded switch
                {
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                    IReadOnlyList<ParkedOp> => null,
                };
            }

            var progressed = false;
            for (var i = 0; i < parked.Count; i++)
            {
                tally.AnnounceIfDue();
                var op = parked[i];
                var outcome = tombstoneHlc > 0 && op.Entry.Hlc <= tombstoneHlc
                    ? new RemoteOpSuperseded(op.Entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
                    : await ApplyRemoteEntryAsync(conn, op.Entry, cancellationToken).ConfigureAwait(false);
                var settled = outcome switch
                {
                    RemoteOpApplied applied => tally.RecordRetried(op.Entry, applied),
                    RemoteOpDuplicate => true,
                    RemoteOpSuperseded => true,
                    RemoteOpInvalid => true,
                    RemoteOpDeferred => false,
                    StorageFailure => false,
                };
                if (outcome is StorageFailure failure)
                {
                    return failure;
                }

                progressed |= outcome is RemoteOpApplied;
                var written = settled || op.Attempts + 1 >= MaxParkAttempts
                    ? await SqliteAdapter.ExecuteAsync(conn, transaction: null, "DELETE FROM _ts_deferred_ops WHERE op_id = @opId;", [("@opId", op.Entry.OpId)], cancellationToken).ConfigureAwait(false)
                    : await SqliteAdapter.ExecuteAsync(
                        conn,
                        transaction: null,
                        "UPDATE _ts_deferred_ops SET attempts = attempts + 1, last_attempt_at = @now WHERE op_id = @opId;",
                        [("@opId", op.Entry.OpId), ("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow()))],
                        cancellationToken).ConfigureAwait(false);
                if (MapReplicationWriteFailure(written) is { } writeFailure)
                {
                    return writeFailure;
                }
            }

            if (!progressed || parked.Count == 0)
            {
                return null;
            }
        }

        return null;
    }

    private static async ValueTask<SqliteQueryOutcome<ParkedOp>> LoadParkedAsync(SqliteConnection conn, CancellationToken cancellationToken) =>
        await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            """
            SELECT source_seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, attempts
            FROM _ts_deferred_ops ORDER BY hlc ASC, origin_node ASC LIMIT @limit;
            """,
            [("@limit", ParkedRetryBatch)],
            static reader => new ParkedOp(
                new OpLogEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8)),
                reader.GetInt32(9)),
            cancellationToken).ConfigureAwait(false);
}
