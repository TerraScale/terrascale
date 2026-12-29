namespace TerraScale.Server.Features.Replication;

public static class KeyAccessLevels
{
    public const int TenantLimits = 1;
    public const int AppReleases = 2;
    public const int QueueLabels = 3;
    public const int Current = QueueLabels;
}

public sealed class FleetKeyAccess(PeerDiscovery discovery, PeerHttpClient peers, ServerConfig config)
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

    internal bool AppScopes => config.IsLocalDev || Level >= KeyAccessLevels.AppReleases;

    internal IResult? CheckAppUpgrade(HttpContext context)
    {
        if (AppScopes)
        {
            return null;
        }

        context.Response.Headers.RetryAfter = "30";
        return Infrastructure.RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "upgrade_in_progress",
            "Every server must finish upgrading before you can deploy apps or grant the new app scopes. Try again shortly.");
    }

    public bool TenantLimits => Level >= KeyAccessLevels.TenantLimits;
}
