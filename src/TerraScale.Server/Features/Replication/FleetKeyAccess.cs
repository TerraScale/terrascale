namespace TerraScale.Server.Features.Replication;

public static class KeyAccessLevels
{
    public const int TenantLimits = 1;
    public const int Current = TenantLimits;
}

public sealed class FleetKeyAccess(PeerDiscovery discovery, PeerHttpClient peers)
{
    public const string UnavailableCode = "key_limits_unavailable";
    public const string UnavailableMessage = "Tenant and project-database limits on keys become available when every TerraScale server runs a version that enforces them. Try again after the current release finishes.";

    public int Level
    {
        get
        {
            var level = KeyAccessLevels.Current;
            foreach (var peer in discovery.GetPeers())
            {
                level = Math.Min(level, peers.KnownKeyAccess(peer.Node));
            }

            return level;
        }
    }

    public bool TenantLimits => Level >= KeyAccessLevels.TenantLimits;
}
