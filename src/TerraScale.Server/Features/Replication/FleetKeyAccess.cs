namespace TerraScale.Server.Features.Replication;

public static class KeyAccessLevels
{
    public const int TenantLimits = 1;
    public const int AppReleases = 2;
    public const int QueueLabels = 3;
    public const int DatabaseForks = 4;
    public const int PreviewIsolation = 5;
    public const int Current = PreviewIsolation;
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

    internal IResult? CheckPreviewUpgrade(HttpContext context)
    {
        if (Level >= KeyAccessLevels.PreviewIsolation)
        {
            return null;
        }
        context.Response.Headers.RetryAfter = "30";
        return Infrastructure.RequestAuth.ErrorResult(503, "upgrade_in_progress", "Wait for all servers to finish upgrading before using previews.");
    }

    internal bool AppScopes => config.IsLocalDev || Level >= KeyAccessLevels.AppReleases;

    internal async ValueTask<IResult?> CheckAppUpgradeAsync(HttpContext context, string? ownerId = null)
    {
        if (AppScopes)
        {
            if (ownerId is null && context.Request.RouteValues["projectId"] is string projectId)
            {
                switch (await context.RequestServices.GetRequiredService<Infrastructure.SystemStore>().GetProjectAsync(projectId, context.RequestAborted).ConfigureAwait(false))
                {
                    case ProjectInfo project:
                        ownerId = project.OwnerId;
                        break;
                    case Infrastructure.SystemNotFound:
                        return Auth.PlatformFeatures.Disabled();
                    case Infrastructure.SystemStorageError:
                        return Infrastructure.RequestAuth.ErrorResult(503, "feature_unavailable", "Feature availability could not be checked.");
                }
            }

            var features = context.RequestServices.GetRequiredService<Auth.FeatureGateStore>();
            return await features.EvaluateAsync(Infrastructure.PlatformIdentity.ProjectId, Auth.PlatformFeatures.Apps, ownerId, context.RequestAborted).ConfigureAwait(false) switch
            {
                Auth.FeatureDecision { Enabled: true } => null,
                Auth.FeatureDecision => Auth.PlatformFeatures.Disabled(),
                Infrastructure.SystemStorageError => Infrastructure.RequestAuth.ErrorResult(503, "feature_unavailable", "Feature availability could not be checked."),
            };
        }

        context.Response.Headers.RetryAfter = "30";
        return Infrastructure.RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "upgrade_in_progress",
            "Every server must finish upgrading before you can deploy apps or grant the new app scopes. Try again shortly.");
    }

    public bool TenantLimits => Level >= KeyAccessLevels.TenantLimits;
}
