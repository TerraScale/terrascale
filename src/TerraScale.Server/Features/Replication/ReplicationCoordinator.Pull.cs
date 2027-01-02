using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private const int MaxPullBatchDatabases = 32;

    private async ValueTask SyncTenantDatabasesFromPeerAsync(
        PeerDescriptor peer,
        List<DatabaseReplicationSummary> candidates,
        CancellationToken cancellationToken)
    {
        if (candidates.Count <= 1 || !_client.SupportsBatchPull(peer.Node))
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                await SyncDatabaseFromPeerAsync(peer, candidates[i], cancellationToken);
            }

            return;
        }

        var batchCandidates = new List<(DatabaseReplicationSummary Remote, long Since, long DeletesSeen)>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            var remote = candidates[i];
            var databaseKey = remote.DatabaseKey;
            var row = ToRow(remote);
            RecordRemoteProgress(peer.Node, row);
            var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
            var epochs = view switch
            {
                RestoreEpochView found => found,
                StorageFailure failure => RecordEpochFailure(peer, failure),
            };
            if (epochs is not { } current)
            {
                NoteRemoteRow(peer.Node, row);
                continue;
            }

            TrackAdoption(current, peer.Node, remote.RestoreEpoch);
            if (remote.RestoreEpoch < Math.Max(current.LocalApplied, current.Authoritative))
            {
                _index.RemoveBehind(databaseKey, peer.Node);
                continue;
            }

            if (remote.RestoreEpoch > current.LocalApplied || current.PendingTieBreak)
            {
                await SyncDatabaseFromPeerAsync(peer, remote, cancellationToken);
                continue;
            }

            if (current.LocallyCold)
            {
                NoteRemoteRow(peer.Node, row);
                continue;
            }

            var deletesSeen = _engine.DatabaseDeletesSeen(databaseKey);
            var cursorOutcome = await _engine.GetPeerCursorAsync(databaseKey, peer.Node, cancellationToken);
            var since = cursorOutcome switch
            {
                long cursor => cursor,
                StorageFailure => -1L,
            };
            if (since < 0)
            {
                NoteRemoteRow(peer.Node, row);
                continue;
            }

            if (since >= remote.LastSeq)
            {
                _index.NoteCursor(databaseKey, peer.Node, since);
                _index.RemoveBehind(databaseKey, peer.Node);
                continue;
            }

            if (since == 0 && remote.LastSeq > _config.SnapshotBootstrapThreshold)
            {
                await SyncDatabaseFromPeerAsync(peer, remote, cancellationToken);
                continue;
            }

            batchCandidates.Add((remote, since, deletesSeen));
        }

        if (batchCandidates.Count == 0)
        {
            return;
        }

        if (batchCandidates.Count == 1)
        {
            await SyncDatabaseFromPeerAsync(peer, batchCandidates[0].Remote, cancellationToken);
            return;
        }

        var offset = 0;
        while (offset < batchCandidates.Count)
        {
            var count = Math.Min(MaxPullBatchDatabases, batchCandidates.Count - offset);
            var items = new List<ReplicationPullBatchItem>(count);
            for (var i = 0; i < count; i++)
            {
                var (remote, since, _) = batchCandidates[offset + i];
                items.Add(new ReplicationPullBatchItem(remote.DatabaseKey, since, _config.PullBatchSize));
            }

            var pulled = await _client.PullBatchAsync(peer, new ReplicationPullBatchRequest(items), cancellationToken);
            switch (pulled)
            {
                case ReplicationPullBatchResponse response:
                    await ApplyBatchedPullResponseAsync(peer, batchCandidates, offset, count, response, cancellationToken);
                    offset += count;
                    break;
                case PeerRouteMissing:
                    for (var i = offset; i < batchCandidates.Count; i++)
                    {
                        await SyncDatabaseFromPeerAsync(peer, batchCandidates[i].Remote, cancellationToken);
                    }

                    return;
                case PeerUnreachable unreachable:
                    RecordUnreachable(unreachable);
                    for (var i = offset; i < batchCandidates.Count; i++)
                    {
                        NoteRemoteRow(peer.Node, ToRow(batchCandidates[i].Remote));
                    }

                    return;
                case PeerRejected rejected:
                    RecordRejected(peer, rejected);
                    for (var i = offset; i < batchCandidates.Count; i++)
                    {
                        NoteRemoteRow(peer.Node, ToRow(batchCandidates[i].Remote));
                    }

                    return;
            }
        }
    }

    private async ValueTask ApplyBatchedPullResponseAsync(
        PeerDescriptor peer,
        List<(DatabaseReplicationSummary Remote, long Since, long DeletesSeen)> batchCandidates,
        int offset,
        int count,
        ReplicationPullBatchResponse response,
        CancellationToken cancellationToken)
    {
        var resultsByDb = new Dictionary<string, ReplicationPullBatchItemResult>(response.Results.Count, StringComparer.Ordinal);
        for (var i = 0; i < response.Results.Count; i++)
        {
            resultsByDb[response.Results[i].DatabaseKey] = response.Results[i];
        }

        var started = _timeProvider.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var (remote, since, deletesSeen) = batchCandidates[offset + i];
            var databaseKey = remote.DatabaseKey;
            if (!resultsByDb.TryGetValue(databaseKey, out var itemResult))
            {
                await SyncDatabaseFromPeerAsync(peer, remote, cancellationToken);
                continue;
            }

            if (itemResult.StatusCode != StatusCodes.Status200OK || itemResult.Response is not { } page)
            {
                if (itemResult.StatusCode != StatusCodes.Status409Conflict)
                {
                    RecordRejected(peer, new PeerRejected(peer.Node, itemResult.StatusCode, itemResult.ErrorMessage ?? itemResult.ErrorCode ?? "Pull batch item rejected.", started));
                }

                NoteRemoteRow(peer.Node, ToRow(remote));
                continue;
            }

            PullStep step;
            long highWaterHint;
            long effectiveCursor;
            await using (await _pullGates.AcquireAsync($"{peer.Node}\n{databaseKey}", cancellationToken))
            {
                if (await _engine.KeepsOwnerOrderAsync(databaseKey, cancellationToken)
                    && !(await _engine.GetPeerCursorAsync(databaseKey, peer.Node, cancellationToken) is long unmoved && unmoved >= since))
                {
                    NoteRemoteRow(peer.Node, ToRow(remote));
                    continue;
                }

                highWaterHint = remote.LastSeq > 0 ? remote.LastSeq : page.HighWaterSeq;
                step = await ApplyPulledAsync(peer, databaseKey, since, deletesSeen, page, cancellationToken);
                var currentCursorOutcome = await _engine.GetPeerCursorAsync(databaseKey, peer.Node, cancellationToken);
                var currentCursor = currentCursorOutcome switch
                {
                    long cursor => cursor,
                    StorageFailure => step.NextSince,
                };
                effectiveCursor = Math.Max(currentCursor, step.NextSince);
            }

            if (!step.Succeeded)
            {
                NoteRemoteRow(peer.Node, ToRow(remote));
                continue;
            }

            if (!step.Continue || (highWaterHint >= 0 && effectiveCursor >= highWaterHint))
            {
                if ((step.CaughtUp || highWaterHint >= 0) && effectiveCursor >= highWaterHint)
                {
                    _index.NoteCursor(databaseKey, peer.Node, effectiveCursor);
                    _index.RemoveBehind(databaseKey, peer.Node);
                    if (page.HasMore && page.HighWaterSeq > effectiveCursor)
                    {
                        OwePeerAndWake(peer.Node);
                    }
                }
                else
                {
                    NoteRemoteRow(peer.Node, ToRow(remote));
                }

                continue;
            }

            var remainder = await PullDatabaseAsync(peer, databaseKey, highWaterHint, cancellationToken);
            if (remainder.CaughtUp)
            {
                _index.RemoveBehind(databaseKey, peer.Node);
            }
            else
            {
                NoteRemoteRow(peer.Node, ToRow(remote));
            }
        }
    }

    private async ValueTask<PullResult> PullDatabaseAsync(
        PeerDescriptor peer,
        string databaseKey,
        long highWaterHint,
        CancellationToken cancellationToken)
    {
        if (RefusesPlatformPull(peer, databaseKey))
        {
            return PullResult.Failed;
        }

        await using var lease = await _pullGates.AcquireAsync($"{peer.Node}\n{databaseKey}", cancellationToken);
        return await PullDatabaseLockedAsync(peer, databaseKey, highWaterHint, cancellationToken);
    }

    private async ValueTask<PullResult> PullDatabaseLockedAsync(
        PeerDescriptor peer,
        string databaseKey,
        long highWaterHint,
        CancellationToken cancellationToken)
    {
        var deletesSeen = _engine.DatabaseDeletesSeen(databaseKey);
        var cursorOutcome = await _engine.GetPeerCursorAsync(databaseKey, peer.Node, cancellationToken);
        var since = cursorOutcome switch
        {
            long cursor => cursor,
            StorageFailure => -1L,
        };

        if (since < 0)
        {
            return PullResult.Failed;
        }

        if (highWaterHint >= 0 && since >= highWaterHint)
        {
            _index.NoteCursor(databaseKey, peer.Node, since);
            return new PullResult(true, -1, false);
        }

        if (since == 0 && highWaterHint > _config.SnapshotBootstrapThreshold)
        {
            since = await BootstrapIfNeverSyncedAsync(peer, databaseKey, cancellationToken);
            if (since < 0)
            {
                return PullResult.Failed;
            }
        }

        var targetSeq = highWaterHint;
        for (var round = 0; round < MaxPullRoundsPerSync; round++)
        {
            var pulled = await _client.PullOpsAsync(peer, databaseKey, since, _config.PullBatchSize, cancellationToken);
            if (pulled is ReplicationPullResponse page && targetSeq < 0)
            {
                targetSeq = page.HighWaterSeq;
            }

            var step = pulled switch
            {
                ReplicationPullResponse response => await ApplyPulledAsync(peer, databaseKey, since, deletesSeen, response, cancellationToken),
                PeerUnreachable unreachable => StopPulling(peer, since, unreachable),
                PeerRejected rejected => StopPulling(peer, since, rejected),
            };

            if (!step.Succeeded)
            {
                return PullResult.Failed;
            }

            if (!step.Continue)
            {
                if (!step.CaughtUp || (targetSeq >= 0 && step.NextSince < targetSeq))
                {
                    return PullResult.Failed;
                }

                _index.NoteCursor(databaseKey, peer.Node, step.NextSince);
                return new PullResult(true, step.OriginMaxHlc, step.Authoritative);
            }

            if (targetSeq >= 0 && step.NextSince >= targetSeq)
            {
                _index.NoteCursor(databaseKey, peer.Node, step.NextSince);
                if (pulled is ReplicationPullResponse { HasMore: true } morePage && morePage.HighWaterSeq > step.NextSince)
                {
                    OwePeerAndWake(peer.Node);
                }

                return new PullResult(true, step.OriginMaxHlc, step.Authoritative);
            }

            since = step.NextSince;
        }

        return PullResult.Failed;
    }

    private async ValueTask<PullStep> ApplyPulledAsync(
        PeerDescriptor peer,
        string databaseKey,
        long since,
        long deletesSeen,
        ReplicationPullResponse response,
        CancellationToken cancellationToken)
    {
        NotePeerSystemSeq(peer.Node, response.SystemSeq);
        if (_engine.DatabaseDeletesSeen(databaseKey) != deletesSeen)
        {
            return PullStep.Stopped(since);
        }

        var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        var epochs = view switch
        {
            RestoreEpochView found => found,
            StorageFailure => (RestoreEpochView?)null,
        };
        if (epochs is not { } current || response.RestoreEpoch < Math.Max(current.LocalApplied, current.Authoritative))
        {
            return PullStep.Stopped(since);
        }

        if (response.RestoreEpoch > current.LocalApplied)
        {
            await AdoptPeerRestoreAsync(peer, databaseKey, response.RestoreEpoch, current.LocallyCold, cancellationToken);
            return PullStep.Stopped(since);
        }

        if (current.PendingTieBreak)
        {
            await RetryPendingTieAsync(peer, databaseKey, current.LocallyCold, cancellationToken);
            return PullStep.Stopped(since);
        }

        var authoritative = response.Exists == true;
        if (response.CompactedThrough > since
            && (since == 0 || (response.Entries.Count == 0 ? response.HighWaterSeq > since : response.Entries[0].Seq > since + 1))
            && await HasNeverSyncedAsync(databaseKey, cancellationToken))
        {
            var imported = await BootstrapFromSnapshotAsync(peer, databaseKey, cancellationToken);
            return imported >= 0
                ? new PullStep(imported, Continue: false, CaughtUp: true, response.OriginMaxHlc ?? -1, authoritative)
                : PullStep.Stopped(since);
        }

        if (response.QueueCompactedThrough > since
            && await CopyQueuesAsync(peer, databaseKey, since, response, cancellationToken) is { } ended)
        {
            return ended;
        }

        if (response.Entries.Count == 0)
        {
            return new PullStep(since, Continue: false, CaughtUp: !response.HasMore, response.OriginMaxHlc ?? -1, authoritative);
        }

        var applied = await ApplyIncomingBatchAsync(databaseKey, response.Entries, response.RestoreEpoch, peer.Node, PeerCursorAdvance.ToLastProcessed, null, cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult { DeferredCount: > 0 } stalled => StopApplying(peer, databaseKey, stalled.StallReason ?? "The batch stalled.", PullStep.Stopped(since)),
            ApplyRemoteBatchResult { OnlyDeleted: true } when !response.HasMore && _engine.DatabaseExists(databaseKey) => PullStep.Stopped(since),
            ApplyRemoteBatchResult result => ResumeApplying(peer, databaseKey, new PullStep(
                Math.Max(since, result.LastProcessedSourceSeq),
                Continue: response.HasMore && result.LastProcessedSourceSeq > since,
                CaughtUp: !response.HasMore,
                response.OriginMaxHlc ?? -1,
                authoritative)),
            ApplyRemoteBatchPartial partial => StopApplying(peer, databaseKey, partial.Failure.Detail, PullStep.Stopped(since)),
            StorageFailure failure => StopApplying(peer, databaseKey, failure.Detail, PullStep.Stopped(since)),
        };
    }

    private PullStep StopApplying(PeerDescriptor peer, string databaseKey, string reason, PullStep step)
    {
        if (_engine.RecordReplicationStreamStopped(databaseKey, peer.Node, ReplicationStreamDirection.Pull))
        {
            LogPullStopped(_logger, databaseKey, peer.Node, reason);
        }

        return step;
    }

    private PullStep ResumeApplying(PeerDescriptor peer, string databaseKey, PullStep step)
    {
        if (_engine.RecordReplicationStreamProgress(databaseKey, peer.Node, ReplicationStreamDirection.Pull))
        {
            LogPullResumed(_logger, databaseKey, peer.Node);
        }

        return step;
    }

    private PullStep StopPulling(PeerDescriptor peer, long since, PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return PullStep.Stopped(since);
    }

    private PullStep StopPulling(PeerDescriptor peer, long since, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return PullStep.Stopped(since);
    }

    private async ValueTask<long> BootstrapIfNeverSyncedAsync(
        PeerDescriptor peer,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        if (HoldsOutdatedCopy(peer.Node, databaseKey, 0) && !_engine.DatabaseExists(databaseKey))
        {
            return -1L;
        }

        await using var lease = await _bootstrapGates.AcquireAsync(databaseKey, cancellationToken);
        if (!await HasNeverSyncedAsync(databaseKey, cancellationToken))
        {
            var cursor = await _engine.GetPeerCursorAsync(databaseKey, peer.Node, cancellationToken);
            return cursor switch
            {
                long value => value,
                StorageFailure => -1L,
            };
        }

        return await BootstrapFromSnapshotAsync(peer, databaseKey, cancellationToken);
    }

    private async ValueTask<bool> HasNeverSyncedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => found.LastSeq == 0 && found.PeerCursors.All(static cursor => cursor.LastSeq == 0),
            StorageFailure => false,
        };
    }

    private async ValueTask<long> BootstrapFromSnapshotAsync(
        PeerDescriptor peer,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(_config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.snapshot");
        var downloaded = await _client.DownloadSnapshotAsync(peer, databaseKey, tempPath, cancellationToken);
        return downloaded switch
        {
            SnapshotDownloaded file => await ImportSnapshotAsync(peer, databaseKey, file, cancellationToken),
            PeerUnreachable unreachable => StopBootstrap(unreachable),
            PeerRejected rejected => StopBootstrap(peer, rejected),
        };
    }

    private async ValueTask<long> ImportSnapshotAsync(PeerDescriptor peer, string databaseKey, SnapshotDownloaded file, CancellationToken cancellationToken)
    {
        var imported = await _engine.ImportSnapshotAsync(databaseKey, file.FilePath, peer.Node, TakesOlder(databaseKey), cancellationToken);
        PeerHttpClient.DiscardFile(file.FilePath);
        var since = imported switch
        {
            SnapshotImported ok => ok.LastSeq,
            SnapshotImportRejected => 0L,
            SnapshotOutdated when _engine.DatabaseExists(databaseKey) => 0L,
            SnapshotOutdated => RefuseOutdated(peer.Node, databaseKey),
            StorageFailure => -1L,
        };

        if (imported is SnapshotOutdated)
        {
            return since;
        }

        if (since < 0)
        {
            _discovery.RecordLocalIssue(peer.Node, $"Snapshot import of {databaseKey} failed locally.");
            return since;
        }

        if (databaseKey == SystemStore.SystemDb && since > 0)
        {
            await SyncMissingBlobsFromPeersAsync(cancellationToken);
        }

        Pulse(databaseKey);
        return since;
    }

    private long StopBootstrap(PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return -1;
    }

    private long StopBootstrap(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return -1;
    }

    private readonly record struct PullStep(long NextSince, bool Continue, bool CaughtUp, long OriginMaxHlc, bool Authoritative, bool Succeeded = true)
    {
        public static PullStep Stopped(long since) => new(since, Continue: false, CaughtUp: false, -1, false, Succeeded: false);
    }

    private readonly record struct PullResult(bool CaughtUp, long OriginMaxHlc, bool Authoritative)
    {
        public static PullResult Failed => new(false, -1, false);
    }

    [LoggerMessage(EventId = 7145, Level = LogLevel.Warning, Message = "Replication pull of {DatabaseKey} from {PeerNode} stopped before the cursor moved: {Reason}")]
    private static partial void LogPullStopped(ILogger logger, string databaseKey, string peerNode, string reason);

    [LoggerMessage(EventId = 7146, Level = LogLevel.Information, Message = "Replication pull of {DatabaseKey} from {PeerNode} is applying again")]
    private static partial void LogPullResumed(ILogger logger, string databaseKey, string peerNode);
}
