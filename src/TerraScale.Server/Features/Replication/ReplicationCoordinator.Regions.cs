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

    public async ValueTask<bool> PullSystemFromPeerAsync(string peerNode, CancellationToken cancellationToken)
    {
        if (_discovery.Find(peerNode) is not { } peer)
        {
            return false;
        }

        return (await PullDatabaseAsync(peer, SystemStore.SystemDb, highWaterHint: -1, cancellationToken)).CaughtUp;
    }

    private async ValueTask<IReadOnlyList<PeerDescriptor>> FilterPeersForDatabaseAsync(
        string databaseKey,
        IReadOnlyList<PeerDescriptor> peers,
        CancellationToken cancellationToken)
    {
        if (peers.Count == 0)
        {
            return peers;
        }

        if (!IsTenantKey(databaseKey))
        {
            return PlatformReplication.IsStore(databaseKey) ? FilterPeersForPlatform(peers) : peers;
        }

        if (_regionCache.TryGet(databaseKey, out var cached))
        {
            return FilterPeersForRegions(peers, cached.Regions);
        }

        var recorded = await LookupRegionsAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => FilterPeersForRegions(peers, record.Regions),
            DatabaseUnrecorded => [],
            StorageFailure => [],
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
