using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private readonly ConcurrentDictionary<string, string> _peerLayouts = new(StringComparer.Ordinal);

    private bool PlatformExchangeAllowed(string node) =>
        _peerLayouts.TryGetValue(node, out var layout)
            ? PlatformReplication.Matches(layout)
            : PlatformStorage.IsResolved && !PlatformStorage.IsSplit;

    private List<string> PendingPlatformStores()
    {
        var stores = PlatformReplication.Stores;
        var pending = new List<string>(stores.Count);
        lock (_settleLock)
        {
            for (var i = 0; i < stores.Count; i++)
            {
                if (!_platformNotFresh.Contains(stores[i]) && !_platformPulled.Contains(stores[i]))
                {
                    pending.Add(stores[i]);
                }
            }
        }

        return pending;
    }

    private bool NotePeerLayout(PeerDescriptor peer, string? layout)
    {
        var normalized = PlatformReplication.Normalize(layout);
        var previous = _peerLayouts.TryGetValue(peer.Node, out var known) ? known : null;
        _peerLayouts[peer.Node] = normalized;
        if (PlatformReplication.Matches(normalized))
        {
            return true;
        }

        if (!string.Equals(previous, normalized, StringComparison.Ordinal))
        {
            LogPlatformLayoutMismatch(_logger, peer.Node, normalized, PlatformReplication.LocalLayout);
        }

        _discovery.RecordLocalIssue(peer.Node, PlatformReplication.MismatchMessage(SystemStore.SystemDb, normalized));
        return false;
    }

    private void SettlePlatform(string node, string store, bool pulled)
    {
        lock (_settleLock)
        {
            _platformSettled.Add((node, store));
            if (pulled)
            {
                _platformPulled.Add(store);
            }
        }

        if (pulled && _platformLedger.Clear(store) is PlatformSyncWriteFailed failed)
        {
            LogPlatformLedgerFailed(_logger, failed.DatabaseKey, failed.Detail);
        }
    }

    private void SettleAllPlatform(string node, bool pulled)
    {
        var stores = PlatformReplication.Stores;
        for (var i = 0; i < stores.Count; i++)
        {
            SettlePlatform(node, stores[i], pulled);
        }
    }

    private async ValueTask DetectFreshPlatformAsync(CancellationToken cancellationToken)
    {
        var stores = PlatformReplication.Stores;
        var clustered = _discovery.GetPeers().Count > 0;
        for (var i = 0; i < stores.Count; i++)
        {
            var store = stores[i];
            var summary = await _engine.GetReplicationSummaryAsync(store, cancellationToken);
            var fresh = summary switch
            {
                DatabaseReplicationSummary found => !found.PeerCursors.Any(static cursor => cursor.LastSeq > 0),
                StorageFailure => true,
            };
            if (summary is DatabaseReplicationSummary known && string.Equals(store, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                NoteSystemSummary(known.LastSeq, known.MaxHlc);
            }

            if (_platformLedger.IsPending(store))
            {
                fresh = true;
                if (clustered)
                {
                    LogPlatformSyncResumed(_logger, store);
                }
            }
            else if (fresh && _platformLedger.MarkPending(store, _timeProvider.GetUtcNow()) is PlatformSyncWriteFailed failed)
            {
                LogPlatformLedgerFailed(_logger, failed.DatabaseKey, failed.Detail);
            }

            if (!fresh)
            {
                lock (_settleLock)
                {
                    _platformNotFresh.Add(store);
                }
            }
        }
    }

    private async ValueTask SyncPlatformWithoutStatusAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var stores = PlatformReplication.Stores;
        var reachable = _discovery.IsReachable(peer.Node);
        for (var i = 0; i < stores.Count; i++)
        {
            var pulled = reachable
                && PlatformExchangeAllowed(peer.Node)
                && (await PullDatabaseAsync(peer, stores[i], highWaterHint: -1, cancellationToken)).CaughtUp;
            if (string.Equals(stores[i], SystemStore.SystemDb, StringComparison.Ordinal))
            {
                _discovery.RecordSystemSyncFinished(peer.Node);
            }

            SettlePlatform(peer.Node, stores[i], pulled);
        }
    }

    private async ValueTask SettleUnlistedPlatformAsync(
        PeerDescriptor peer,
        IReadOnlyList<DatabaseReplicationSummary> listed,
        CancellationToken cancellationToken)
    {
        if (!PlatformStorage.IsSplit)
        {
            return;
        }

        var stores = PlatformReplication.Stores;
        for (var i = 0; i < stores.Count; i++)
        {
            if (!PlatformReplication.IsSplitOnlyStore(stores[i]) || Lists(listed, stores[i]))
            {
                continue;
            }

            var pulled = _discovery.IsReachable(peer.Node)
                && (await PullDatabaseAsync(peer, stores[i], highWaterHint: -1, cancellationToken)).CaughtUp;
            SettlePlatform(peer.Node, stores[i], pulled);
        }
    }

    private static bool Lists(IReadOnlyList<DatabaseReplicationSummary> listed, string databaseKey)
    {
        for (var i = 0; i < listed.Count; i++)
        {
            if (string.Equals(listed[i].DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool RefusesPlatformPull(PeerDescriptor peer, string databaseKey) =>
        PlatformReplication.IsStore(databaseKey) && !PlatformExchangeAllowed(peer.Node);

    private IReadOnlyList<PeerDescriptor> FilterPeersForPlatform(IReadOnlyList<PeerDescriptor> peers)
    {
        for (var i = 0; i < peers.Count; i++)
        {
            if (PlatformExchangeAllowed(peers[i].Node))
            {
                continue;
            }

            var allowed = new List<PeerDescriptor>(peers.Count);
            for (var j = 0; j < peers.Count; j++)
            {
                if (PlatformExchangeAllowed(peers[j].Node))
                {
                    allowed.Add(peers[j]);
                }
            }

            return allowed;
        }

        return peers;
    }

    private bool WaitsAcrossPlatformStores(string databaseKey, CausalBookmark bookmark) =>
        PlatformStorage.IsSplit
        && bookmark.Hlc > 0
        && string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal)
        && !string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal);

    private async ValueTask<CheckWatermarkOutcome> HasReachedPlatformBookmarkAsync(
        string databaseKey,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        var first = await _engine.HasReachedBookmarkAsync(databaseKey, bookmark, cancellationToken);
        var reachedFirst = first switch
        {
            bool found => found,
            StorageFailure => false,
        };
        if (reachedFirst || first is StorageFailure || !WaitsAcrossPlatformStores(databaseKey, bookmark))
        {
            return first;
        }

        var stores = PlatformReplication.Stores;
        for (var i = 0; i < stores.Count; i++)
        {
            if (string.Equals(stores[i], databaseKey, StringComparison.Ordinal) || !_engine.DatabaseExists(stores[i]))
            {
                continue;
            }

            var checkedStore = await _engine.HasReachedBookmarkAsync(stores[i], bookmark, cancellationToken);
            var reached = checkedStore switch
            {
                bool found => found,
                StorageFailure => false,
            };
            if (reached)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<TargetedPullResult> RunPlatformTargetedPullAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> stores = PlatformStorage.IsSplit && string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal)
            ? PlatformReplication.Stores
            : [databaseKey];
        if (stores.Count == 1)
        {
            var single = await PullDatabaseAsync(peer, stores[0], highWaterHint: -1, cancellationToken);
            return single.CaughtUp
                ? new TargetedPullResult(single.OriginMaxHlc, single.Authoritative)
                : TargetedPullResult.Failed;
        }

        var tasks = new Task<PullResult>[stores.Count];
        for (var i = 0; i < stores.Count; i++)
        {
            tasks[i] = PullDatabaseAsync(peer, stores[i], highWaterHint: -1, cancellationToken).AsTask();
        }

        var results = await Task.WhenAll(tasks);
        var originMaxHlc = 0L;
        var authoritative = true;
        for (var i = 0; i < results.Length; i++)
        {
            if (!results[i].CaughtUp)
            {
                return TargetedPullResult.Failed;
            }

            originMaxHlc = Math.Max(originMaxHlc, results[i].OriginMaxHlc);
            authoritative &= results[i].Authoritative;
        }

        return new TargetedPullResult(originMaxHlc, authoritative);
    }

    private void PulseSharedPlatformWaiters(string databaseKey)
    {
        if (PlatformStorage.IsSplit && PlatformReplication.IsSplitOnlyStore(databaseKey))
        {
            Pulse(SystemStore.SystemDb);
        }
    }

    [LoggerMessage(EventId = 7190, Level = LogLevel.Error, Message = "Replication peer {Node} reports platform layout {RemoteLayout} but this node uses {LocalLayout}; platform stores are not exchanged with it")]
    private static partial void LogPlatformLayoutMismatch(ILogger logger, string node, string remoteLayout, string localLayout);

    [LoggerMessage(EventId = 7191, Level = LogLevel.Warning, Message = "Replication platform sync ledger for {DatabaseKey} could not be written: {Detail}")]
    private static partial void LogPlatformLedgerFailed(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7192, Level = LogLevel.Warning, Message = "Replication platform store {DatabaseKey} did not finish its first sync before the last restart; it is pulled again from a peer before this node reports ready")]
    private static partial void LogPlatformSyncResumed(ILogger logger, string databaseKey);
}
