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
            return new PullResult(true, -1);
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
            var step = pulled switch
            {
                ReplicationPullResponse response => await ApplyPulledAsync(peer, databaseKey, since, response, cancellationToken),
                PeerUnreachable unreachable => StopPulling(peer, since, unreachable.Reason),
                PeerRejected rejected => StopPulling(peer, since, Describe(rejected)),
            };

            if (!step.Continue)
            {
                return new PullResult(step.CaughtUp, step.CaughtUp ? step.OriginMaxHlc : -1);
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
        _discovery.Record(peer.Node, null);
        var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        var epochs = view switch
        {
            RestoreEpochView found => found,
            StorageFailure => (RestoreEpochView?)null,
        };
        if (epochs is not { } current || response.RestoreEpoch < Math.Max(current.LocalApplied, current.Authoritative))
        {
            return new PullStep(since, Continue: false, CaughtUp: false, -1);
        }

        if (response.RestoreEpoch > current.LocalApplied)
        {
            await AdoptPeerRestoreAsync(peer, databaseKey, response.RestoreEpoch, current.LocallyCold, cancellationToken);
            return new PullStep(since, Continue: false, CaughtUp: false, -1);
        }

        if (response.Entries.Count == 0)
        {
            return new PullStep(since, Continue: false, CaughtUp: !response.HasMore, response.OriginMaxHlc ?? -1);
        }

        var applied = await ApplyIncomingBatchAsync(databaseKey, response.Entries, peer.Node, PeerCursorAdvance.ToLastProcessed, null, cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult result => new PullStep(
                Math.Max(since, result.LastProcessedSourceSeq),
                Continue: response.HasMore && result.DeferredCount == 0 && result.LastProcessedSourceSeq > since,
                CaughtUp: !response.HasMore && result.DeferredCount == 0,
                response.OriginMaxHlc ?? -1),
            ApplyRemoteBatchPartial => new PullStep(since, Continue: false, CaughtUp: false, -1),
            StorageFailure => new PullStep(since, Continue: false, CaughtUp: false, -1),
        };
    }

    private PullStep StopPulling(PeerDescriptor peer, long since, string error)
    {
        _discovery.Record(peer.Node, error);
        return new PullStep(since, Continue: false, CaughtUp: false, -1);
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
        var tempPath = Path.Combine(_config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid()}.snapshot");
        var downloaded = await _client.DownloadSnapshotAsync(peer, databaseKey, tempPath, cancellationToken);
        return downloaded switch
        {
            SnapshotDownloaded file => await ImportSnapshotAsync(peer, databaseKey, file, cancellationToken),
            PeerUnreachable unreachable => StopBootstrap(peer, unreachable.Reason),
            PeerRejected rejected => StopBootstrap(peer, Describe(rejected)),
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
            _discovery.Record(peer.Node, $"Snapshot import of {databaseKey} failed.");
            return since;
        }

        if (databaseKey == SystemStore.SystemDb && since > 0)
        {
            await SyncMissingBlobsFromPeersAsync(cancellationToken);
        }

        Pulse(databaseKey);
        return since;
    }

    private long StopBootstrap(PeerDescriptor peer, string error)
    {
        _discovery.Record(peer.Node, error);
        return -1;
    }

    private readonly record struct PullStep(long NextSince, bool Continue, bool CaughtUp, long OriginMaxHlc);

    private readonly record struct PullResult(bool CaughtUp, long OriginMaxHlc)
    {
        public static PullResult Failed => new(false, -1);
    }
}
