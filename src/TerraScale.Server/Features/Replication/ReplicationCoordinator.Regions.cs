using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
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

        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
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

        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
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
        if (!IsTenantKey(databaseKey) || peers.Count == 0)
        {
            return peers;
        }

        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => FilterPeersForRegions(peers, record.Regions),
            DatabaseUnrecorded => [],
            StorageFailure => [],
        };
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
