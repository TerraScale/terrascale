using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeUsageWorker(
    ServerConfig config, BillingStore store, StripeAdapter stripe, TimeProvider timeProvider,
    ILogger<StripeUsageWorker> logger, PeerDiscovery? discovery = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.AutomaticUsageBilling && !config.PreviewUsageBilling)
        {
            return;
        }
        await Task.Delay(TimeSpan.FromSeconds(20), timeProvider, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), timeProvider);
        do
        {
            try
            {
                if (!CanSample(out var primary))
                {
                    continue;
                }
                var outcome = await store.RunUsagePassAsync(stripe, primary, stoppingToken);
                var result = outcome switch
                {
                    UsagePassComplete pass => pass,
                    BillingStorageError => new UsagePassComplete(0, 1),
                };
                if (result.Deferred != 0)
                {
                    Deferred(logger, result.Deferred);
                }
                if (result.Posted != 0)
                {
                    Posted(logger, result.Posted);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                Unexpected(logger, ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private bool CanSample(out bool primary)
    {
        primary = true;
        if (discovery is null || !discovery.IsConfigured)
        {
            return config.Regions.Count == 1 && config.PeersFile is null;
        }
        var peers = discovery.GetPeers();
        primary = peers.All(peer => string.CompareOrdinal(config.Node, peer.Node) <= 0);
        return peers.Count > 0 && discovery.HasFinishedSystemSyncWithEveryPeer()
            && peers.All(peer => discovery.IsReachable(peer.Node) &&
                (peer.Region != config.Region || string.CompareOrdinal(config.Node, peer.Node) <= 0));
    }

    [LoggerMessage(7951, LogLevel.Error, "Deferred {Count} usage billing operations")]
    private static partial void Deferred(ILogger logger, int count);

    [LoggerMessage(7952, LogLevel.Information, "Recorded {Count} Stripe usage invoice items")]
    private static partial void Posted(ILogger logger, int count);

    [LoggerMessage(7953, LogLevel.Error, "Stripe usage pass interrupted by {ErrorType}")]
    private static partial void Unexpected(ILogger logger, string errorType);
}
