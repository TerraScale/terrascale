using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private sealed record CachedDatabaseRegions(IReadOnlyList<string>? Regions);

    private readonly Lock _regionCacheLock = new();
    private readonly BoundedLruCache<CachedDatabaseRegions> _regionCache = new(BoundedLruCache<CachedDatabaseRegions>.DefaultCapacity);
    private long _regionCacheVersion;

    public string? ResolvePeerRegion(string? peerNode)
    {
        if (string.IsNullOrWhiteSpace(peerNode))
        {
            return null;
        }

        if (_discovery.Find(peerNode) is { } active)
        {
            return DatabaseRegions.NormalizeRegion(active.Region);
        }

        if (_index.GetPeer(peerNode) is { } known)
        {
            return DatabaseRegions.NormalizeRegion(known.Region);
        }

        return DatabaseRegions.NormalizeRegion(PeerListParser.DeriveRegion(peerNode.Trim()));
    }

    public async ValueTask<bool> IsRegionExplicitlyExcludedAsync(string databaseKey, string? region, CancellationToken cancellationToken)
    {
        if (!IsTenantKey(databaseKey))
        {
            return false;
        }

        if (_regionCache.TryGet(databaseKey, out var cached))
        {
            return !DatabaseRegions.AllowsRegion(cached.Regions, region);
        }

        var recorded = await LookupRegionsAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => !DatabaseRegions.AllowsRegion(record.Regions, region),
            DatabaseUnrecorded => false,
            StorageFailure => false,
        };
    }

    public async ValueTask<bool> IsRegionAllowedForPeerAsync(string databaseKey, string? peerRegion, CancellationToken cancellationToken)
    {
        if (!IsTenantKey(databaseKey))
        {
            return true;
        }

        if (_regionCache.TryGet(databaseKey, out var cached))
        {
            return DatabaseRegions.AllowsRegion(cached.Regions, peerRegion);
        }

        var recorded = await LookupRegionsAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => DatabaseRegions.AllowsRegion(record.Regions, peerRegion),
            DatabaseUnrecorded => false,
            StorageFailure => false,
        };
    }

    public ValueTask<bool> IsLocalRegionAllowedAsync(string databaseKey, CancellationToken cancellationToken) =>
        IsRegionAllowedForPeerAsync(databaseKey, _config.Region, cancellationToken);

    public static readonly TimeSpan RequestCatchUpLimit = TimeSpan.FromSeconds(10);

    public ValueTask<bool> PullSystemFromPeerAsync(string peerNode, CancellationToken cancellationToken) =>
        PullPlatformStoreFromPeerAsync(peerNode, SystemStore.SystemDb, RequestCatchUpLimit, cancellationToken);

    public async ValueTask<long?> GetSystemPeerCursorAsync(string peerNode, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(peerNode))
        {
            return null;
        }

        var outcome = await _engine.GetPeerCursorAsync(SystemStore.SystemDb, peerNode, cancellationToken);
        return outcome switch
        {
            long cursor when cursor >= 0 => cursor,
            _ => null,
        };
    }

    public async ValueTask<bool> TryApplyInlineSystemOpsAsync(
        string peerNode,
        long since,
        IReadOnlyList<OpLogEntry> entries,
        long restoreEpoch,
        CancellationToken cancellationToken)
    {
        if (_discovery.Find(peerNode) is not { } peer || RefusesPlatformPull(peer, SystemStore.SystemDb))
        {
            return false;
        }

        using var limit = new CancellationTokenSource(RequestCatchUpLimit, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await using var lease = await _pullGates.AcquireAsync($"{peer.Node}\n{SystemStore.SystemDb}", linked.Token);
            var view = await ReadRestoreEpochViewAsync(SystemStore.SystemDb, linked.Token);
            var epochs = view switch
            {
                RestoreEpochView found => found,
                StorageFailure => (RestoreEpochView?)null,
            };
            if (epochs is not { } current
                || restoreEpoch != current.LocalApplied
                || restoreEpoch < current.Authoritative
                || current.PendingTieBreak)
            {
                return false;
            }

            if (entries.Count == 0)
            {
                return true;
            }

            var applied = await ApplyIncomingBatchAsync(
                SystemStore.SystemDb,
                entries,
                restoreEpoch,
                peer.Node,
                PeerCursorAdvance.ToLastProcessed,
                null,
                linked.Token);
            if (applied is ApplyRemoteBatchResult { DeferredCount: 0 } result)
            {
                _index.NoteCursor(SystemStore.SystemDb, peer.Node, Math.Max(since, result.LastProcessedSourceSeq));
                return true;
            }

            return false;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async ValueTask<bool> PullPlatformStoreFromPeerAsync(string peerNode, string databaseKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_discovery.Find(peerNode) is not { } peer || RefusesPlatformPull(peer, databaseKey))
        {
            return false;
        }

        using var limit = new CancellationTokenSource(timeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var stage = "waiting for another copy of this store from this peer to finish";
        try
        {
            await using var lease = await _pullGates.AcquireAsync($"{peer.Node}\n{databaseKey}", linked.Token);
            stage = "pulling it";
            return (await PullDatabaseLockedAsync(peer, databaseKey, highWaterHint: -1, linked.Token)).CaughtUp;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogRequestCatchUpTimedOut(_logger, databaseKey, peerNode, timeout.TotalSeconds, stage);
            return false;
        }
    }

    [LoggerMessage(EventId = 7193, Level = LogLevel.Warning, Message = "A request stopped waiting for platform store {DatabaseKey} from peer {Node} after {Seconds} s while {Stage}; it answers as not caught up and background replication continues")]
    private static partial void LogRequestCatchUpTimedOut(ILogger logger, string databaseKey, string node, double seconds, string stage);

    private async ValueTask<IReadOnlyList<PeerDescriptor>> FilterPeersForDatabaseAsync(
        string databaseKey,
        IReadOnlyList<PeerDescriptor> peers,
        CancellationToken cancellationToken) =>
        (await FilterPeersForDatabaseWithStatusAsync(databaseKey, peers, cancellationToken)).Peers;

    private async ValueTask<(IReadOnlyList<PeerDescriptor> Peers, bool LookupFailed)> FilterPeersForDatabaseWithStatusAsync(
        string databaseKey,
        IReadOnlyList<PeerDescriptor> peers,
        CancellationToken cancellationToken)
    {
        if (peers.Count == 0)
        {
            return (peers, false);
        }

        if (!IsTenantKey(databaseKey))
        {
            return (PlatformReplication.IsStore(databaseKey) ? FilterPeersForPlatform(peers) : peers, false);
        }

        if (_regionCache.TryGet(databaseKey, out var cached))
        {
            return (FilterPeersForRegions(peers, cached.Regions), false);
        }

        var recorded = await LookupRegionsAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => (FilterPeersForRegions(peers, record.Regions), false),
            DatabaseUnrecorded => ([], false),
            StorageFailure => ([], true),
        };
    }

    private async ValueTask<DatabaseRecordOutcome> LookupRegionsAsync(string databaseKey, CancellationToken cancellationToken)
    {
        long version;
        lock (_regionCacheLock)
        {
            version = _regionCacheVersion;
        }

        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
        if (recorded is DatabaseRecorded found)
        {
            lock (_regionCacheLock)
            {
                if (version == _regionCacheVersion)
                {
                    _regionCache.Set(databaseKey, new CachedDatabaseRegions(found.Regions));
                }
            }
        }

        return recorded;
    }

    private void InvalidateRegionsIfSystemChanged(IReadOnlyList<OpLogEntry> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Collection is "databases" or "projects" || string.Equals(entry.Kind, OpLogKinds.DatabaseDelete, StringComparison.Ordinal))
            {
                InvalidateRegionCache();
                return;
            }
        }
    }

    private void InvalidateRegionCache(string? databaseKey = null)
    {
        lock (_regionCacheLock)
        {
            _regionCacheVersion++;
            if (databaseKey is null)
            {
                _regionCache.Clear();
            }
            else
            {
                _regionCache.Remove(databaseKey);
            }
        }
    }

    private static IReadOnlyList<PeerDescriptor> FilterPeersForRegions(
        IReadOnlyList<PeerDescriptor> peers,
        IReadOnlyList<string>? regions)
    {
        if (regions is null || regions.Count == 0 || peers.Count == 0)
        {
            return peers;
        }

        List<PeerDescriptor>? allowed = null;
        for (var i = 0; i < peers.Count; i++)
        {
            if (DatabaseRegions.AllowsRegion(regions, peers[i].Region))
            {
                allowed ??= new List<PeerDescriptor>(peers.Count);
                allowed.Add(peers[i]);
            }
        }

        return allowed ?? [];
    }
}
