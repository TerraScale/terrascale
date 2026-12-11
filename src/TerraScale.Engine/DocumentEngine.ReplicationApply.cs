using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxAcceptedSkips = 4096;

    private const int SkipLookupChunk = 400;

    private const int MaxCleanBatchOps = 256;

    private async ValueTask<ApplyRemoteBatchOutcome> RunApplyRemoteBatchAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip> skipped,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var slot = _hot.Peek(databaseKey);
            RetryBacklog backlog;
            if (slot?.DeferredOpsState == DeferredOpsState.None)
            {
                if (tombstoneHlc > 0 && await RaiseEpochFloorAsync(conn, tombstoneHlc, cancellationToken).ConfigureAwait(false) is { } floorFailure)
                {
                    tally.NoteRetryFailure(floorFailure);
                }

                backlog = new RetryBacklog(false, false, false);
            }
            else
            {
                backlog = await DrainRetryBacklogAsync(conn, databaseKey, tally, tombstoneHlc, BatchStartRetryOps, cancellationToken).ConfigureAwait(false);
                var cleanBacklog = !backlog.Parked && !backlog.Waiting && !backlog.InvalidLetters && tally.RetryFailure is null && !tally.MoreDue;
                slot?.SetDeferredOpsState(cleanBacklog ? DeferredOpsState.None : DeferredOpsState.Present);
            }

            if (CanTryCleanBatch(entries, tombstoneHlc, tally, backlog)
                && await TryApplyCleanBatchAsync(conn, tally, databaseKey, entries, 0, entries.Count, sourcePeerNode, cursorAdvance, skipped, cancellationToken).ConfigureAwait(false))
            {
                return tally.ToResult();
            }

            var appliedBefore = tally.AppliedEntries.Count;
            for (var i = 0; i < entries.Count; i++)
            {
                if (tombstoneHlc == 0 && !tally.Waiters && !backlog.Parked && !backlog.Waiting && !backlog.InvalidLetters && tally.RetryFailure is null)
                {
                    var runEnd = FindCleanDocumentRun(entries, i);
                    if (runEnd - i >= 2
                        && await TryApplyCleanBatchAsync(conn, tally, databaseKey, entries, i, runEnd, sourcePeerNode: null, cursorAdvance, skipped, cancellationToken).ConfigureAwait(false))
                    {
                        i = runEnd - 1;
                        continue;
                    }
                }

                if (entries[i] is not { } received)
                {
                    continue;
                }

                var entry = OpLogApplier.WithPayloadEpoch(received);

                var outcome = tombstoneHlc > 0 && entry.Hlc <= tombstoneHlc
                    ? new RemoteOpSuperseded(entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
                    : await ApplyRemoteEntryAsync(conn, databaseKey, entry, cancellationToken).ConfigureAwait(false);
                var step = outcome switch
                {
                    RemoteOpApplied applied => AppliedRemote(tally, entry, applied),
                    RemoteOpDuplicate duplicate => tally.Duplicate(entry, duplicate),
                    RemoteOpSuperseded superseded => tally.Superseded(entry, superseded),
                    RemoteOpInvalid invalid => await DeadLetterOrStallAsync(conn, tally, entry, invalid, cancellationToken).ConfigureAwait(false),
                    RemoteOpDeferred deferred => await ParkOrStallAsync(conn, tally, databaseKey, entry, sourcePeerNode, deferred, cancellationToken).ConfigureAwait(false),
                    StorageFailure stopped => tally.Failed(stopped),
                };
                tally.AnnounceIfDue();
                if (step == BatchStep.Stop)
                {
                    break;
                }
            }

            if (tally.Failure is null && tally.Waiters && tally.AppliedEntries.Count > appliedBefore)
            {
                var wake = WakeKeys(tally.AppliedEntries.GetRange(appliedBefore, tally.AppliedEntries.Count - appliedBefore));
                tally.MoreDue |= await RetryParkedOpsAsync(conn, databaseKey, tally, wake, HoldRetryOps, tombstoneHlc, cancellationToken).ConfigureAwait(false);
            }

            if (tally.MoreDue || ContainsDrop(entries))
            {
                RequestParkedDrain(databaseKey);
            }

            var failure = tally.Failure;
            long cursorSeq = 0;
            if (!string.IsNullOrEmpty(sourcePeerNode) && tally.LastProcessedSourceSeq > 0)
            {
                var target = await ResolveCursorTargetAsync(conn, sourcePeerNode, entries, skipped, tally, cursorAdvance, cancellationToken).ConfigureAwait(false);
                cursorSeq = target switch
                {
                    long seq => seq,
                    StorageFailure => 0L,
                };
                failure ??= target switch
                {
                    long => null,
                    StorageFailure f => f,
                };
            }

            var finalized = await FinalizeBatchAsync(conn, tally, sourcePeerNode, cursorSeq, cancellationToken).ConfigureAwait(false);
            failure ??= finalized;
            RecordStaleIncarnations(databaseKey, tally, finalized);
            if (tally.ParkedCount > 0 || tally.DeadLetters.Count > 0 || tally.MoreDue)
            {
                slot?.SetDeferredOpsState(DeferredOpsState.Present);
            }

            await RefreshDatabaseBacklogAsync(conn, databaseKey, tally, backlog, cancellationToken).ConfigureAwait(false);
            if (!_databaseBacklogs.ContainsKey(databaseKey) && tally.ParkedCount == 0 && tally.DeadLetters.Count == 0 && !tally.MoreDue && !tally.Waiters && tally.RetryFailure is null)
            {
                slot?.SetDeferredOpsState(DeferredOpsState.None);
            }

            var result = tally.ToResult();
            if (failure is not { } failed)
            {
                return result;
            }

            return result.AppliedEntries.Count > 0 ? new ApplyRemoteBatchPartial(result, failed) : failed;
        }
    }

    private static int FindCleanDocumentRun(IReadOnlyList<OpLogEntry> entries, int start)
    {
        var limit = Math.Min(entries.Count, start + MaxCleanBatchOps);
        var i = start;
        while (i < limit)
        {
            if (entries[i] is { } received && (!IsDocumentKind(received.Kind) || OpLogApplier.Validate(OpLogApplier.WithPayloadEpoch(received)) is not null))
            {
                break;
            }
            i++;
        }

        return i;
    }

    private static bool CanTryCleanBatch(IReadOnlyList<OpLogEntry> entries, long tombstoneHlc, RemoteBatchTally tally, RetryBacklog backlog) =>
        entries.Count is > 0 and <= MaxCleanBatchOps
        && tombstoneHlc == 0
        && !tally.Waiters
        && !backlog.Parked
        && !backlog.Waiting
        && !backlog.InvalidLetters
        && tally.RetryFailure is null
        && FindCleanDocumentRun(entries, 0) == entries.Count;

    private static async ValueTask<bool> RollbackCleanAsync(SqliteTransaction tx)
    {
        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
        return false;
    }

    private async ValueTask<bool> TryApplyCleanBatchAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        int start,
        int end,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip> skipped,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        if (await LoadCatalogAsync(databaseKey, conn, tx, cancellationToken).ConfigureAwait(false) is not CompiledSchemaCatalog catalog)
        {
            return await RollbackCleanAsync(tx).ConfigureAwait(false);
        }

        var histories = HistoriesFor(databaseKey);
        var staged = new List<(OpLogEntry Entry, ApplyRemoteOpOutcome Outcome)>(end - start);
        long lastSourceSeq = 0;
        var processedCount = 0;
        for (var i = start; i < end; i++)
        {
            if (entries[i] is not { } received)
            {
                continue;
            }

            var entry = OpLogApplier.WithPayloadEpoch(received);
            Clock.Observe(entry.Hlc);
            var presence = await OpLogApplier.OpExistsAsync(conn, tx, entry.OpId, cancellationToken).ConfigureAwait(false);
            if (presence is StorageFailure)
            {
                return await RollbackCleanAsync(tx).ConfigureAwait(false);
            }

            ApplyRemoteOpOutcome outcome = presence is bool exists && exists
                ? new RemoteOpDuplicate(entry.OpId)
                : await OpLogApplier.StageNewAsync(conn, tx, catalog, entry, histories, now, cancellationToken).ConfigureAwait(false);
            if (outcome is not (RemoteOpApplied or RemoteOpSuperseded or RemoteOpDuplicate))
            {
                return await RollbackCleanAsync(tx).ConfigureAwait(false);
            }

            staged.Add((entry, outcome));
            processedCount++;
            lastSourceSeq = entry.Seq;
        }

        if (!string.IsNullOrEmpty(sourcePeerNode) && lastSourceSeq > 0)
        {
            var cursorTarget = cursorAdvance == PeerCursorAdvance.WhenContiguous
                ? await ContiguousCursorAsync(conn, tx, sourcePeerNode, entries, skipped, processedCount, cancellationToken).ConfigureAwait(false)
                : (PeerCursorOutcome)lastSourceSeq;
            if (cursorTarget is not long cursorSeq)
            {
                return await RollbackCleanAsync(tx).ConfigureAwait(false);
            }

            if (cursorSeq > 0
                && MapReplicationWriteFailure(await OpLogWriter.UpsertPeerCursorAsync(conn, tx, sourcePeerNode, cursorSeq, now, cancellationToken).ConfigureAwait(false)) is not null)
            {
                return await RollbackCleanAsync(tx).ConfigureAwait(false);
            }
        }

        if (await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false) is not int)
        {
            return await RollbackCleanAsync(tx).ConfigureAwait(false);
        }

        for (var i = 0; i < staged.Count; i++)
        {
            var (entry, outcome) = staged[i];
            if (outcome is RemoteOpApplied applied)
            {
                RefreshHotSlotForRemoteOp(databaseKey, entry, applied: true, applied.LocalSeq);
                AppliedRemote(tally, entry, applied);
            }
            else if (outcome is RemoteOpSuperseded superseded)
            {
                RefreshHotSlotForRemoteOp(databaseKey, entry, applied: false, superseded.LocalSeq);
                tally.Superseded(entry, superseded);
            }
            else if (outcome is RemoteOpDuplicate duplicate)
            {
                tally.Duplicate(entry, duplicate);
            }
        }

        tally.AnnouncePending();
        RecordStaleIncarnations(databaseKey, tally, null);
        return true;
    }

    private static bool MovesCollectionEpoch(OpLogEntry entry) =>
        string.Equals(entry.Kind, OpLogKinds.CollectionDrop, StringComparison.Ordinal)
        || (string.Equals(entry.Kind, OpLogKinds.CollectionCreate, StringComparison.Ordinal) && !entry.Payload.Contains(OpLogApplier.EpochedMarker, StringComparison.Ordinal));

    private static bool ContainsDrop(IReadOnlyList<OpLogEntry> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { Kind: OpLogKinds.CollectionDrop })
            {
                return true;
            }
        }

        return false;
    }

    private BatchStep AppliedRemote(RemoteBatchTally tally, OpLogEntry entry, RemoteOpApplied applied)
    {
        TrackAppliedDatabaseDelete(entry);
        return tally.Applied(entry, applied);
    }

    private async ValueTask<BatchStep> ParkOrStallAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        string databaseKey,
        OpLogEntry entry,
        string? sourcePeerNode,
        RemoteOpDeferred deferred,
        CancellationToken cancellationToken)
    {
        tally.Note(deferred);
        var waitKey = await ResolveWaitKeyAsync(conn, tally.Schemas, entry, deferred, cancellationToken).ConfigureAwait(false);
        if (waitKey is StorageFailure keyFailure)
        {
            return tally.Failed(keyFailure);
        }

        var key = waitKey switch
        {
            string found => found,
            StorageFailure => string.Empty,
        };
        await RegisterBeforeFirstParkAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var parked = await ParkDeferredAsync(conn, null, entry, sourcePeerNode, deferred.Reason, key, cancellationToken).ConfigureAwait(false);
        return parked switch
        {
            int rows when rows > 0 => tally.RecordParked(entry),
            int => tally.Stalled(
                deferred,
                $"The parked-op table is full ({MaxParkedOps} ops); op '{entry.OpId}' stays at its source until parked ops drain. It was deferred because: {deferred.Reason}"),
            SqliteUniqueViolation u => tally.Failed(new StorageFailure(u.Detail)),
            SqliteForeignKeyViolation fk => tally.Failed(new StorageFailure(fk.Detail)),
            SqliteConstraintViolation c => tally.Failed(new StorageFailure(c.Detail)),
            SqliteBusy b => tally.Failed(new StorageFailure(b.Detail)),
            SqliteStorageFailure f => tally.Failed(new StorageFailure(f.Detail)),
        };
    }

    private static async ValueTask<BatchStep> DeadLetterOrStallAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        OpLogEntry entry,
        RemoteOpInvalid invalid,
        CancellationToken cancellationToken)
    {
        if (tally.LetterRoom is null)
        {
            var room = await DeadLetterRoomAsync(conn, tally.DeadLetters.Count, cancellationToken).ConfigureAwait(false);
            if (room is StorageFailure roomFailure)
            {
                return tally.Failed(roomFailure);
            }

            tally.LetterRoom = room switch
            {
                int free => free,
                StorageFailure => 0,
            };
        }

        if (tally.LetterRoom <= 0)
        {
            return tally.Stalled(
                invalid,
                $"The dead-letter table is full ({MaxDeadLetters} letters); invalid op '{entry.OpId}' stays at its source. It is invalid because: {invalid.Reason}");
        }

        tally.LetterRoom--;
        return tally.Invalid(entry, invalid);
    }

    private async ValueTask<StorageFailure?> FinalizeBatchAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        string? sourcePeerNode,
        long cursorSeq,
        CancellationToken cancellationToken)
    {
        var advance = !string.IsNullOrEmpty(sourcePeerNode) && cursorSeq > 0;
        if (!advance && tally.DeadLetters.Count == 0 && tally.ResolvedOpIds.Count == 0)
        {
            return null;
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        var written = await WriteDeadLettersAsync(conn, tx, tally.DeadLetters, now, cancellationToken).ConfigureAwait(false)
            ?? await ClearResolvedDeadLettersAsync(conn, tx, tally.ResolvedOpIds, cancellationToken).ConfigureAwait(false);
        if (written is null && advance && sourcePeerNode is { } peer)
        {
            written = MapReplicationWriteFailure(await OpLogWriter.UpsertPeerCursorAsync(conn, tx, peer, cursorSeq, now, cancellationToken).ConfigureAwait(false));
        }

        if (written is { } failure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return failure;
        }

        return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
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
            ? await ContiguousCursorAsync(conn, null, sourcePeerNode, entries, skipped, tally.ProcessedCount, cancellationToken).ConfigureAwait(false)
            : tally.LastProcessedSourceSeq;

    private static async ValueTask<PeerCursorOutcome> ContiguousCursorAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string sourcePeerNode,
        IReadOnlyList<OpLogEntry> entries,
        IReadOnlyList<OpLogSkip> skipped,
        int processedCount,
        CancellationToken cancellationToken)
    {
        var current = await ReadPeerCursorAsync(conn, tx, sourcePeerNode, cancellationToken).ConfigureAwait(false);
        return current switch
        {
            long cursor => await ContiguousFromCursorAsync(conn, tx, sourcePeerNode, entries, skipped, processedCount, cursor, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<PeerCursorOutcome> ContiguousFromCursorAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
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

        if (skipped.Count == 0)
        {
            return ExtendContiguous(cursor, covered, Array.Empty<OpLogSkip>());
        }

        var known = await KnownSkipsAsync(conn, tx, sourcePeerNode, cursor, maxProcessedSeq, entrySeqs, seenOpIds, skipped, cancellationToken).ConfigureAwait(false);
        return known switch
        {
            IReadOnlyList<OpLogSkip> present => ExtendContiguous(cursor, covered, present),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ReadOpLogSkipsOutcome> KnownSkipsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string sourcePeerNode,
        long cursor,
        long maxProcessedSeq,
        HashSet<long> entrySeqs,
        HashSet<string> seenOpIds,
        IReadOnlyList<OpLogSkip> skipped,
        CancellationToken cancellationToken)
    {
        var limit = Math.Min(skipped.Count, MaxAcceptedSkips);
        var candidates = new List<OpLogSkip>(limit);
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

            candidates.Add(skip);
        }

        var present = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; start < candidates.Count; start += SkipLookupChunk)
        {
            var count = Math.Min(SkipLookupChunk, candidates.Count - start);
            var parameters = new List<(string Name, object? Value)>(count + 1) { ("@sourcePeer", sourcePeerNode) };
            var names = new string[count];
            for (var i = 0; i < count; i++)
            {
                names[i] = $"@op{i}";
                parameters.Add((names[i], candidates[start + i].OpId));
            }

            var found = await SqliteAdapter.QueryAsync(
                conn,
                transaction: tx,
                $"SELECT op_id FROM _ts_oplog WHERE origin_node <> @sourcePeer AND op_id IN ({string.Join(", ", names)});",
                parameters,
                static reader => reader.GetString(0),
                cancellationToken).ConfigureAwait(false);
            switch (found)
            {
                case IReadOnlyList<string> rows:
                    present.UnionWith(rows);
                    break;
                case SqliteBusy b:
                    return new StorageFailure(b.Detail);
                case SqliteStorageFailure f:
                    return new StorageFailure(f.Detail);
            }
        }

        var known = new List<OpLogSkip>(present.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (present.Contains(candidates[i].OpId))
            {
                known.Add(candidates[i]);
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

    private ValueTask<StorageFailure?> AdvancePeerCursorAsync(
        SqliteConnection conn,
        string sourcePeerNode,
        long seq,
        CancellationToken cancellationToken) =>
        AdvancePeerCursorAsync(conn, tx: null, sourcePeerNode, seq, cancellationToken);

    private async ValueTask<StorageFailure?> AdvancePeerCursorAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string sourcePeerNode,
        long seq,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var cursor = await OpLogWriter.UpsertPeerCursorAsync(conn, tx, sourcePeerNode, seq, now, cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(cursor);
    }

    private ValueTask<ApplyRemoteOpOutcome> ApplyRemoteEntryAsync(
        SqliteConnection conn,
        OpLogEntry entry,
        CancellationToken cancellationToken) =>
        ApplyRemoteEntryAsync(conn, databaseKey: null, entry, cancellationToken);

    private async ValueTask<ApplyRemoteOpOutcome> ApplyRemoteEntryAsync(
        SqliteConnection conn,
        string? databaseKey,
        OpLogEntry entry,
        CancellationToken cancellationToken)
    {
        entry = OpLogApplier.WithPayloadEpoch(entry);
        if (OpLogApplier.Validate(entry) is { } invalid)
        {
            return invalid;
        }

        Clock.Observe(entry.Hlc);
        BumpTombstoneEpoch(entry);
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        var presence = await OpLogApplier.OpExistsAsync(conn, tx, entry.OpId, cancellationToken).ConfigureAwait(false);
        var duplicateCheck = presence switch
        {
            bool exists when exists => (ApplyRemoteOpOutcome?)new RemoteOpDuplicate(entry.OpId),
            bool => null,
            StorageFailure f => f,
        };
        if (duplicateCheck is { } done)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            BumpTombstoneEpoch(entry);
            return done;
        }

        var catalogOutcome = databaseKey is not null
            ? await LoadCatalogAsync(databaseKey, conn, tx, cancellationToken).ConfigureAwait(false)
            : await LoadCatalogFromDbAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        if (catalogOutcome is StorageFailure catalogFailure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            BumpTombstoneEpoch(entry);
            return catalogFailure;
        }

        var catalog = catalogOutcome switch
        {
            CompiledSchemaCatalog c => c,
            StorageFailure => null!,
        };
        var histories = databaseKey is not null ? HistoriesFor(databaseKey) : null;
        var staged = await OpLogApplier.StageNewAsync(conn, tx, catalog, entry, histories, now, cancellationToken).ConfigureAwait(false);
        if (databaseKey is not null && staged is RemoteOpApplied or RemoteOpSuperseded && MovesCollectionEpoch(entry))
        {
            ForgetCollectionEpoch(databaseKey, entry.Collection);
        }
        ApplyRemoteOpOutcome outcome = staged switch
        {
            RemoteOpApplied => await CommitRemoteAsync(tx, staged, entry.OpId, cancellationToken).ConfigureAwait(false),
            RemoteOpSuperseded => await CommitRemoteAsync(tx, staged, entry.OpId, cancellationToken).ConfigureAwait(false),
            RemoteOpDuplicate => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
            RemoteOpDeferred => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
            RemoteOpInvalid => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
            StorageFailure => await RollbackRemoteAsync(tx, staged).ConfigureAwait(false),
        };
        if (databaseKey is not null && outcome is RemoteOpApplied or RemoteOpSuperseded)
        {
            var localSeq = outcome switch
            {
                RemoteOpApplied applied => applied.LocalSeq,
                RemoteOpSuperseded superseded => superseded.LocalSeq,
                RemoteOpDuplicate => 0L,
                RemoteOpDeferred => 0L,
                RemoteOpInvalid => 0L,
                StorageFailure => 0L,
            };
            RefreshHotSlotForRemoteOp(databaseKey, entry, outcome is RemoteOpApplied, localSeq);
        }
        BumpTombstoneEpoch(entry);
        return outcome;
    }

    private static async ValueTask<LoadCatalogOutcome> LoadCatalogFromDbAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        var schemasOutcome = await LoadSchemasAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return schemasOutcome switch
        {
            Dictionary<string, CollectionDefinition> schemas => CompiledSchemaCatalog.Build(schemas),
            StorageFailure f => f,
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

    private void RefreshHotSlotForRemoteOp(string databaseKey, OpLogEntry entry, bool applied, long localSeq)
    {
        if (IsSchemaOpKind(entry.Kind))
        {
            SqliteAdapter.ClearCollectionStatements(DatabasePath(databaseKey));
        }

        if (_hot.Peek(databaseKey) is not { } slot)
        {
            return;
        }

        if (IsSchemaOpKind(entry.Kind))
        {
            slot.InvalidateCatalog();
        }
        else if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
        {
            if (slot.DisplacedUniquesState == 1)
            {
                slot.SetDisplacedUniquesState(0);
            }
        }
        else if (applied
            && string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal)
            && string.Equals(entry.Kind, OpLogKinds.DatabaseDelete, StringComparison.Ordinal)
            && EngineJson.ParseDatabaseDelete(entry.Payload) is DatabaseDeletePayload payload)
        {
            slot.UpsertTombstone(payload.DatabaseKey, entry.Hlc, entry.OriginNode);
        }

        if (localSeq > 0 || entry.Hlc > 0)
        {
            slot.UpdateOriginWatermark(entry.OriginNode, localSeq, entry.Hlc);
        }
    }

    private void RefreshHotSlotForRemoteOps(string databaseKey, IReadOnlyList<OpLogEntry> applied)
    {
        for (var i = 0; i < applied.Count; i++)
        {
            RefreshHotSlotForRemoteOp(databaseKey, applied[i], applied: true, localSeq: 0L);
        }
    }

    private static bool IsSchemaOpKind(string kind) =>
        kind is OpLogKinds.CollectionCreate
            or OpLogKinds.CollectionAddField
            or OpLogKinds.CollectionAddRelation
            or OpLogKinds.IndexCreate
            or OpLogKinds.IndexDrop
            or OpLogKinds.CollectionDrop
            or OpLogKinds.CollectionDropField
            or OpLogKinds.CollectionDropRelation;
}
