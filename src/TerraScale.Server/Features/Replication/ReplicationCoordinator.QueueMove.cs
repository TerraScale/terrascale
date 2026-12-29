using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public bool IsQueueNodeReady =>
        Volatile.Read(ref _startupFailure) is null
        && !Retirement.Sealed
        && CatalogCurrent
        && InitialSyncComplete;

    public async ValueTask<(long LastSeq, long RestoreEpoch)?> GetLocalQueueWatermarkAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var summary = await _engine.GetHeldReplicationSummaryAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return summary switch
        {
            DatabaseReplicationSummary found => (found.LastSeq, found.RestoreEpoch),
            StorageFailure => null,
        };
    }

    public async ValueTask<bool> HasQueueSeqAsync(string databaseKey, string originNode, long minSeq, long restoreEpoch, CancellationToken cancellationToken)
    {
        var local = await _engine.GetHeldReplicationSummaryAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (local is not DatabaseReplicationSummary summary || summary.RestoreEpoch != restoreEpoch)
        {
            return false;
        }
        if (minSeq <= 0)
        {
            return true;
        }
        if (string.Equals(originNode, _config.NodeId, StringComparison.Ordinal))
        {
            return summary.LastSeq >= minSeq;
        }
        var cursor = await _engine.GetPeerCursorAsync(databaseKey, originNode, cancellationToken).ConfigureAwait(false);
        return cursor is long applied && applied >= minSeq;
    }

    public async ValueTask<bool> SyncQueueFromPeerAsync(string fromNode, string databaseKey, long minSeq, long restoreEpoch, CancellationToken cancellationToken)
    {
        if (await HasQueueSeqAsync(databaseKey, fromNode, minSeq, restoreEpoch, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        if (_discovery.Find(fromNode) is not { } peer)
        {
            return false;
        }
        var pulled = await PullDatabaseAsync(peer, databaseKey, highWaterHint: minSeq, cancellationToken).ConfigureAwait(false);
        if (!pulled.CaughtUp)
        {
            return false;
        }
        return await HasQueueSeqAsync(databaseKey, fromNode, minSeq, restoreEpoch, cancellationToken).ConfigureAwait(false);
    }
}