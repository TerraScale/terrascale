using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxParkedOps = 10_000;

    private const int ParkedRetryBatch = 256;

    private const int ParkedRetryPasses = 8;

    private const int MaxListedDeferredOps = 1000;

    private static readonly TimeSpan ParkBaseBackoff = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan ParkMaxBackoff = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ParkRetention = TimeSpan.FromHours(24);

    private const string ParkDeferredSql = """
        INSERT INTO _ts_deferred_ops (op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, attempts, reason, first_deferred_at, last_attempt_at, next_attempt_at)
        SELECT @opId, @sourcePeer, @sourceSeq, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt, 0, @reason, @now, @now, @next
        WHERE (SELECT COUNT(*) FROM _ts_deferred_ops) < @max OR EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE op_id = @opId)
        ON CONFLICT(op_id) DO UPDATE SET attempts = attempts + 1, reason = excluded.reason, last_attempt_at = excluded.last_attempt_at, next_attempt_at = excluded.next_attempt_at;
        """;

    private const string ParkedColumns = "source_seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, attempts, source_peer, first_deferred_at";

    private const string LoadDueParkedSql = $"""
        SELECT {ParkedColumns} FROM _ts_deferred_ops
        WHERE next_attempt_at <= @now
        ORDER BY next_attempt_at ASC, hlc ASC, origin_node ASC LIMIT @limit;
        """;

    private const string LoadAllParkedSql = $"""
        SELECT {ParkedColumns} FROM _ts_deferred_ops
        ORDER BY last_attempt_at ASC, hlc ASC, origin_node ASC LIMIT @limit;
        """;

    private readonly record struct ParkedOp(OpLogEntry Entry, string SourcePeer, int Attempts, string FirstDeferredAt);

    private enum ParkedRetryResult
    {
        Applied,
        Resolved,
        Waiting,
    }

    private readonly union ParkedRetryOutcome(ParkedRetryResult, StorageFailure);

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
                SELECT op_id, origin_node, hlc, kind, collection, doc_id, attempts, reason, first_deferred_at, last_attempt_at, next_attempt_at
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
                    reader.GetString(8),
                    reader.GetString(9),
                    reader.GetString(10)),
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
        SqliteTransaction? tx,
        OpLogEntry entry,
        string? sourcePeerNode,
        string reason,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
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
                ("@reason", reason),
                ("@now", QueryCompiler.FormatTimestamp(now)),
                ("@next", QueryCompiler.FormatTimestamp(now + ParkBaseBackoff)),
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
        var progressed = tally.AppliedCount > 0;
        for (var pass = 0; pass < ParkedRetryPasses; pass++)
        {
            var loaded = await LoadParkedAsync(conn, progressed, cancellationToken).ConfigureAwait(false);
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

            progressed = false;
            for (var i = 0; i < parked.Count; i++)
            {
                tally.AnnounceIfDue();
                var retried = await RetryParkedOpAsync(conn, tally, parked[i], tombstoneHlc, cancellationToken).ConfigureAwait(false);
                switch (retried)
                {
                    case ParkedRetryResult result:
                        progressed |= result == ParkedRetryResult.Applied;
                        break;
                    case StorageFailure failure:
                        return failure;
                }
            }

            if (!progressed || parked.Count == 0)
            {
                return null;
            }
        }

        return null;
    }

    private async ValueTask<ParkedRetryOutcome> RetryParkedOpAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        ParkedOp op,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var outcome = tombstoneHlc > 0 && op.Entry.Hlc <= tombstoneHlc
            ? new RemoteOpSuperseded(op.Entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
            : await ApplyRemoteEntryAsync(conn, op.Entry, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        return outcome switch
        {
            RemoteOpApplied applied => await SettleParkedAsync(conn, op, ParkedRetryResult.Applied, () => tally.RecordRetried(op.Entry, applied), cancellationToken).ConfigureAwait(false),
            RemoteOpDuplicate => await SettleParkedAsync(conn, op, ParkedRetryResult.Resolved, static () => { }, cancellationToken).ConfigureAwait(false),
            RemoteOpSuperseded => await SettleParkedAsync(conn, op, ParkedRetryResult.Resolved, static () => { }, cancellationToken).ConfigureAwait(false),
            RemoteOpInvalid invalid => await MoveParkedToDeadLettersAsync(conn, tally, op, DeadLetterReasons.Invalid, invalid.Reason, now, cancellationToken).ConfigureAwait(false),
            RemoteOpDeferred deferred when QueryCompiler.ParseTimestamp(op.FirstDeferredAt) + ParkRetention <= now =>
                await MoveParkedToDeadLettersAsync(conn, tally, op, DeadLetterReasons.ParkExpired, $"Still deferred after {ParkRetention.TotalHours:0} hours: {deferred.Reason}", now, cancellationToken).ConfigureAwait(false),
            RemoteOpDeferred deferred => await RescheduleParkedAsync(conn, op, deferred.Reason, now, cancellationToken).ConfigureAwait(false),
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<ParkedRetryOutcome> SettleParkedAsync(
        SqliteConnection conn,
        ParkedOp op,
        ParkedRetryResult result,
        Action record,
        CancellationToken cancellationToken)
    {
        var deleted = await SqliteAdapter.ExecuteAsync(conn, transaction: null, "DELETE FROM _ts_deferred_ops WHERE op_id = @opId;", [("@opId", op.Entry.OpId)], cancellationToken).ConfigureAwait(false);
        if (MapReplicationWriteFailure(deleted) is { } failure)
        {
            return failure;
        }

        record();
        return result;
    }

    private static async ValueTask<ParkedRetryOutcome> RescheduleParkedAsync(
        SqliteConnection conn,
        ParkedOp op,
        string reason,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var updated = await SqliteAdapter.ExecuteAsync(
            conn,
            transaction: null,
            "UPDATE _ts_deferred_ops SET attempts = attempts + 1, reason = @reason, last_attempt_at = @now, next_attempt_at = @next WHERE op_id = @opId;",
            [
                ("@opId", op.Entry.OpId),
                ("@reason", reason),
                ("@now", QueryCompiler.FormatTimestamp(now)),
                ("@next", QueryCompiler.FormatTimestamp(now + ParkBackoff(op.Attempts + 1))),
            ],
            cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(updated) is { } failure ? failure : ParkedRetryResult.Waiting;
    }

    private static async ValueTask<ParkedRetryOutcome> MoveParkedToDeadLettersAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        ParkedOp op,
        string reasonCode,
        string reason,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var letter = new PendingDeadLetter(op.Entry, op.SourcePeer, reasonCode, reason, op.Attempts + 1, op.FirstDeferredAt);
        await using var tx = conn.BeginTransaction();
        var written = await WriteDeadLettersAsync(conn, tx, [letter], QueryCompiler.FormatTimestamp(now), cancellationToken).ConfigureAwait(false)
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, "DELETE FROM _ts_deferred_ops WHERE op_id = @opId;", [("@opId", op.Entry.OpId)], cancellationToken).ConfigureAwait(false));
        if (written is { } failure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return failure;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            return commitFailure;
        }

        tally.RecordMovedToDeadLetters();
        return ParkedRetryResult.Resolved;
    }

    private static TimeSpan ParkBackoff(int attempts)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 20);
        var delay = ParkBaseBackoff * (1L << exponent);
        return delay < ParkMaxBackoff ? delay : ParkMaxBackoff;
    }

    private async ValueTask<SqliteQueryOutcome<ParkedOp>> LoadParkedAsync(SqliteConnection conn, bool includeNotDue, CancellationToken cancellationToken) =>
        await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            includeNotDue ? LoadAllParkedSql : LoadDueParkedSql,
            includeNotDue
                ? [("@limit", ParkedRetryBatch)]
                : [("@limit", ParkedRetryBatch), ("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow()))],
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
                reader.GetString(10),
                reader.GetInt32(9),
                reader.GetString(11)),
            cancellationToken).ConfigureAwait(false);
}
