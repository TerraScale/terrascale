using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxAcceptedSkips = 4096;

    private async ValueTask<ApplyRemoteBatchOutcome> RunApplyRemoteBatchAsync(
        SqliteConnection conn,
        IReadOnlyList<OpLogEntry> entries,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip> skipped,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var tally = new RemoteBatchTally();
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry is null)
                {
                    continue;
                }

                var outcome = tombstoneHlc > 0 && entry.Hlc <= tombstoneHlc
                    ? new RemoteOpSuperseded(entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
                    : await ApplyRemoteEntryAsync(conn, entry, cancellationToken).ConfigureAwait(false);
                if (tally.Record(entry, outcome) == BatchStep.Stop)
                {
                    break;
                }
            }

            var failure = tally.Failure;
            if (!string.IsNullOrEmpty(sourcePeerNode) && tally.LastProcessedSourceSeq > 0)
            {
                var target = await ResolveCursorTargetAsync(conn, sourcePeerNode, entries, skipped, tally, cursorAdvance, cancellationToken).ConfigureAwait(false);
                var cursorFailure = target switch
                {
                    long seq when seq > 0 => await AdvancePeerCursorAsync(conn, sourcePeerNode, seq, cancellationToken).ConfigureAwait(false),
                    long => null,
                    StorageFailure f => f,
                };
                failure ??= cursorFailure;
            }

            var result = tally.ToResult();
            if (failure is not { } failed)
            {
                return result;
            }

            return result.AppliedEntries.Count > 0 ? new ApplyRemoteBatchPartial(result, failed) : failed;
        }
    }

    private static async ValueTask<PeerCursorOutcome> ResolveCursorTargetAsync(
        SqliteConnection conn,
        string sourcePeerNode,
        IReadOnlyList<OpLogEntry> entries,
        IReadOnlyList<OpLogSkip> skipped,
        RemoteBatchTally tally,
        PeerCursorAdvance cursorAdvance,
        CancellationToken cancellationToken) =>
        cursorAdvance == PeerCursorAdvance.WhenContiguous
            ? await ContiguousCursorAsync(conn, sourcePeerNode, entries, skipped, tally.ProcessedCount, cancellationToken).ConfigureAwait(false)
            : tally.LastProcessedSourceSeq;

    private static async ValueTask<PeerCursorOutcome> ContiguousCursorAsync(
        SqliteConnection conn,
        string sourcePeerNode,
        IReadOnlyList<OpLogEntry> entries,
        IReadOnlyList<OpLogSkip> skipped,
        int processedCount,
        CancellationToken cancellationToken)
    {
        var current = await ReadPeerCursorAsync(conn, sourcePeerNode, cancellationToken).ConfigureAwait(false);
        return current switch
        {
            long cursor => await ContiguousFromCursorAsync(conn, sourcePeerNode, entries, skipped, processedCount, cursor, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<PeerCursorOutcome> ContiguousFromCursorAsync(
        SqliteConnection conn,
        string sourcePeerNode,
        IReadOnlyList<OpLogEntry> entries,
        IReadOnlyList<OpLogSkip> skipped,
        int processedCount,
        long cursor,
        CancellationToken cancellationToken)
    {
        var covered = new HashSet<long>();
        var entrySeqs = new HashSet<long>();
        var seenOpIds = new HashSet<string>(StringComparer.Ordinal);
        long maxProcessedSeq = 0;
        var seenProcessed = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry is null)
            {
                continue;
            }

            entrySeqs.Add(entry.Seq);
            if (!string.IsNullOrEmpty(entry.OpId))
            {
                seenOpIds.Add(entry.OpId);
            }

            if (seenProcessed < processedCount)
            {
                seenProcessed++;
                if (entry.Seq > maxProcessedSeq)
                {
                    maxProcessedSeq = entry.Seq;
                }

                if (entry.Seq > cursor)
                {
                    covered.Add(entry.Seq);
                }
            }
        }

        var known = await KnownSkipsAsync(conn, sourcePeerNode, cursor, maxProcessedSeq, entrySeqs, seenOpIds, skipped, cancellationToken).ConfigureAwait(false);
        return known switch
        {
            IReadOnlyList<OpLogSkip> present => ExtendContiguous(cursor, covered, present),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ReadOpLogSkipsOutcome> KnownSkipsAsync(
        SqliteConnection conn,
        string sourcePeerNode,
        long cursor,
        long maxProcessedSeq,
        HashSet<long> entrySeqs,
        HashSet<string> seenOpIds,
        IReadOnlyList<OpLogSkip> skipped,
        CancellationToken cancellationToken)
    {
        var limit = Math.Min(skipped.Count, MaxAcceptedSkips);
        var known = new List<OpLogSkip>(limit);
        for (var i = 0; i < limit; i++)
        {
            var skip = skipped[i];
            if (skip is null
                || skip.Seq <= cursor
                || skip.Seq >= maxProcessedSeq
                || entrySeqs.Contains(skip.Seq)
                || string.IsNullOrEmpty(skip.OpId)
                || !seenOpIds.Add(skip.OpId))
            {
                continue;
            }

            var found = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT 1 FROM _ts_oplog WHERE op_id = @op AND origin_node <> @sourcePeer LIMIT 1;",
                [("@op", skip.OpId), ("@sourcePeer", sourcePeerNode)],
                static reader => reader.GetInt64(0),
                cancellationToken).ConfigureAwait(false);
            switch (found)
            {
                case IReadOnlyList<long> rows when rows.Count > 0:
                    known.Add(skip);
                    break;
                case IReadOnlyList<long>:
                    break;
                case SqliteBusy b:
                    return new StorageFailure(b.Detail);
                case SqliteStorageFailure f:
                    return new StorageFailure(f.Detail);
            }
        }

        return known;
    }

    private static long ExtendContiguous(long cursor, HashSet<long> covered, IReadOnlyList<OpLogSkip> knownSkips)
    {
        for (var i = 0; i < knownSkips.Count; i++)
        {
            covered.Add(knownSkips[i].Seq);
        }

        var next = cursor;
        while (covered.Contains(next + 1))
        {
            next++;
        }

        return next > cursor ? next : 0;
    }

    private async ValueTask<ReadOpLogSkipsOutcome> RunReadForeignOpsAsync(
        SqliteConnection conn,
        long afterSeq,
        long uptoSeq,
        int limit,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT seq, op_id
                FROM _ts_oplog
                WHERE seq > @after AND seq <= @upto AND origin_node <> @self
                ORDER BY seq ASC
                LIMIT @limit;
                """,
                [("@after", afterSeq), ("@upto", uptoSeq), ("@self", nodeId), ("@limit", limit)],
                static reader => new OpLogSkip(reader.GetInt64(0), reader.GetString(1)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<OpLogSkip> skips => (ReadOpLogSkipsOutcome)skips,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<StorageFailure?> AdvancePeerCursorAsync(
        SqliteConnection conn,
        string sourcePeerNode,
        long seq,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var cursor = await OpLogWriter.UpsertPeerCursorAsync(conn, sourcePeerNode, seq, now, cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(cursor);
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
}
