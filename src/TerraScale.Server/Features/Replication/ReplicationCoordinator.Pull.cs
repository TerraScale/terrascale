using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private async ValueTask<PullResult> PullDatabaseAsync(
        PeerDescriptor peer,
        string databaseKey,
        long highWaterHint,
        CancellationToken cancellationToken)
    {
        await using var lease = await _pullGates.AcquireAsync($"{peer.Node}\n{databaseKey}", cancellationToken);
        return await PullDatabaseLockedAsync(peer, databaseKey, highWaterHint, cancellationToken);
    }

    private async ValueTask<PullResult> PullDatabaseLockedAsync(
        PeerDescriptor peer,
        string databaseKey,
        long highWaterHint,
        CancellationToken cancellationToken)
    {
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

        for (var round = 0; round < MaxPullRoundsPerSync; round++)
        {
            var pulled = await _client.PullOpsAsync(peer, databaseKey, since, _config.PullBatchSize, cancellationToken);
            if (pulled is ReplicationPullResponse page)
            {
                highWaterHint = Math.Max(highWaterHint, page.HighWaterSeq);
            }

            var step = pulled switch
            {
                ReplicationPullResponse response => await ApplyPulledAsync(peer, databaseKey, since, response, cancellationToken),
                PeerUnreachable unreachable => StopPulling(peer, since, unreachable),
                PeerRejected rejected => StopPulling(peer, since, rejected),
            };

            if (!step.Continue)
            {
                if (!step.CaughtUp || step.NextSince < highWaterHint)
                {
                    return PullResult.Failed;
                }

                _index.NoteCursor(databaseKey, peer.Node, step.NextSince);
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
        ReplicationPullResponse response,
        CancellationToken cancellationToken)
    {
        NotePeerSystemSeq(peer.Node, response.SystemSeq);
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
        if (response.Entries.Count == 0)
        {
            return new PullStep(since, Continue: false, CaughtUp: !response.HasMore, response.OriginMaxHlc ?? -1, authoritative);
        }

        var applied = await ApplyIncomingBatchAsync(databaseKey, response.Entries, response.RestoreEpoch, peer.Node, PeerCursorAdvance.ToLastProcessed, null, cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult { DeferredCount: > 0 } stalled => StopApplying(peer, databaseKey, stalled.StallReason ?? "The batch stalled.", PullStep.Stopped(since)),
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
        var imported = await _engine.ImportSnapshotAsync(databaseKey, file.FilePath, peer.Node, cancellationToken);
        PeerHttpClient.DiscardFile(file.FilePath);
        var since = imported switch
        {
            SnapshotImported ok => ok.LastSeq,
            SnapshotImportRejected => 0L,
            StorageFailure => -1L,
        };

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

    private readonly record struct PullStep(long NextSince, bool Continue, bool CaughtUp, long OriginMaxHlc, bool Authoritative)
    {
        public static PullStep Stopped(long since) => new(since, Continue: false, CaughtUp: false, -1, false);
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
