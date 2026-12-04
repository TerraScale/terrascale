using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Discovery;

public static class LiveRegions
{
    public const string Healthy = "healthy";
    public const string Unreachable = "unreachable";
    public const string Pending = "pending";

    public static IReadOnlyList<RegionPeer> Snapshot(ServerConfig config, PeerDiscovery discovery)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discovery);
        var regions = new List<RegionPeer> { new(config.Region, config.Node, config.PublicUrl, Healthy) };
        foreach (var peer in discovery.GetSyncStates())
        {
            if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
            {
                continue;
            }

            regions.Add(new RegionPeer(peer.Region, peer.Node, string.Empty, Status(peer)));
        }

        return regions;
    }

    private static string Status(PeerSyncState peer) =>
        (peer.Reachable, peer.LastSuccessAt) switch
        {
            (false, _) => Unreachable,
            (true, null) => Pending,
            (true, not null) => Healthy,
        };
}
