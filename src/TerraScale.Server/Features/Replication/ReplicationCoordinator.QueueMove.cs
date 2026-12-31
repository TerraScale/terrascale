using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public readonly record struct QueueProgressSnapshot(
    string DatabaseKey,
    long RestoreEpoch,
    long OwnerCursor,
    long LastSeq,
    long MaxHlc);

public sealed partial class ReplicationCoordinator
{
    private Action<string, int>? _peerQueueLeaseVersion;

    public void WhenPeerQueueLeaseVersionSeen(Action<string, int> callback) =>
        Volatile.Write(ref _peerQueueLeaseVersion, callback);

    public bool IsQueueNodeReady =>
        Volatile.Read(ref _startupFailure) is null
        && !Retirement.Sealed
        && CatalogCurrent
        && InitialSyncComplete;

    public bool TryGetLocalQueueWatermarkFast(string databaseKey, out long lastSeq, out long restoreEpoch)
    {
        if (_engine.TryGetCachedLocalWatermark(databaseKey, out lastSeq, out restoreEpoch))
        {
            return true;
        }
        if (_index.Get(databaseKey) is { } row)
        {
            lastSeq = row.LastSeq;
            restoreEpoch = row.RestoreEpoch;
            return true;
        }
        lastSeq = 0;
        restoreEpoch = 0;
        return false;
    }

    public IReadOnlyList<QueueProgressSnapshot> GetQueueProgress(string ownerNode, IReadOnlyList<string> databaseKeys)
    {
        var result = new QueueProgressSnapshot[databaseKeys.Count];
        for (var i = 0; i < databaseKeys.Count; i++)
        {
            var key = databaseKeys[i];
            if (_index.Get(key) is { } row)
            {
                result[i] = new QueueProgressSnapshot(key, row.RestoreEpoch, row.CursorFor(ownerNode), row.LastSeq, row.MaxHlc);
            }
            else
            {
                result[i] = new QueueProgressSnapshot(key, -1, -1, -1, -1);
            }
        }
        return result;
    }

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
        if (_index.Get(databaseKey) is { } row && row.RestoreEpoch == restoreEpoch)
        {
            if (minSeq <= 0)
            {
                return true;
            }
            if (string.Equals(originNode, _config.NodeId, StringComparison.Ordinal))
            {
                if (row.LastSeq >= minSeq) { return true; }
            }
            else if (row.CursorFor(originNode) >= minSeq)
            {
                return true;
            }
        }

        return await HoldsLogThroughAsync(databaseKey, originNode, minSeq, restoreEpoch, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> HoldsLogThroughAsync(string databaseKey, string originNode, long minSeq, long restoreEpoch, CancellationToken cancellationToken)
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

    public async ValueTask<bool?> TrackLogLifeAsync(string fromNode, string databaseKey, long life, CancellationToken cancellationToken)
    {
        if (_engine.ReadsLogLife(databaseKey, fromNode, life))
        {
            return false;
        }

        await using var lease = await _pullGates.AcquireAsync($"{fromNode}\n{databaseKey}", cancellationToken).ConfigureAwait(false);
        return await _engine.TrackLogLifeAsync(databaseKey, fromNode, life, cancellationToken).ConfigureAwait(false) switch
        {
            true => ReadAgain(databaseKey, fromNode),
            false => false,
            StorageFailure => null,
        };
    }

    public async ValueTask<bool> RereadPeerAsync(string fromNode, string databaseKey, CancellationToken cancellationToken)
    {
        await using var lease = await _pullGates.AcquireAsync($"{fromNode}\n{databaseKey}", cancellationToken).ConfigureAwait(false);
        return await _engine.RereadPeerAsync(databaseKey, fromNode, cancellationToken).ConfigureAwait(false) is null && ReadAgain(databaseKey, fromNode);
    }

    private bool ReadAgain(string databaseKey, string fromNode)
    {
        _index.NoteReread(databaseKey, fromNode);
        RequestCatchUp(databaseKey);
        return true;
    }

    public async ValueTask ReadLogAsync(string fromNode, string databaseKey, CancellationToken cancellationToken)
    {
        if (_discovery.Find(fromNode) is { } peer)
        {
            await PullDatabaseAsync(peer, databaseKey, highWaterHint: -1, cancellationToken).ConfigureAwait(false);
        }

        RequestCatchUp(databaseKey);
    }

    public async ValueTask<bool> SyncQueueFromPeerAsync(string fromNode, string databaseKey, long minSeq, long restoreEpoch, CancellationToken cancellationToken)
    {
        if (await HoldsLogThroughAsync(databaseKey, fromNode, minSeq, restoreEpoch, cancellationToken).ConfigureAwait(false))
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
        return await HoldsLogThroughAsync(databaseKey, fromNode, minSeq, restoreEpoch, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> PullQueueGapsFromPeerAsync(string fromNode, string databaseKey, CancellationToken cancellationToken)
    {
        if (_discovery.Find(fromNode) is not { } peer)
        {
            return false;
        }
        var pulled = await PullDatabaseAsync(peer, databaseKey, highWaterHint: -1, cancellationToken).ConfigureAwait(false);
        return pulled.CaughtUp;
    }
}