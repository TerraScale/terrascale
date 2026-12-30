using TerraScale.Engine;
using TerraScale.Server.Features.Hosting.Observe.Browser;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed class AppAnalyticsFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        var analyticsConfig = AppAnalyticsConfig.FromEnvironment(config);
        services.AddSingleton(analyticsConfig);
        services.AddSingleton<AppAnalyticsPeerClient>();
        services.AddSingleton(sp =>
        {
            var discovery = sp.GetRequiredService<PeerDiscovery>();
            var peerClient = sp.GetRequiredService<AppAnalyticsPeerClient>();
            var time = sp.GetRequiredService<TimeProvider>();
            return new AppAnalyticsKeyStore(
                analyticsConfig.Node,
                analyticsConfig.Region,
                time,
                analyticsConfig.KeyRolloverGrace,
                discovery.GetPeers,
                peerClient.FetchKeyFromPeersAsync,
                peerClient.AnnounceKeyToPeersAsync);
        });
        services.AddSingleton<AppAnalyticsAggregator>();
        services.AddSingleton<IAppAnalyticsSink>(static sp => sp.GetRequiredService<AppAnalyticsAggregator>());
        services.AddSingleton<AppAnalyticsStore>();
        services.AddSingleton<AppAnalyticsCluster>();
        services.AddSingleton<AppObserveRateLimiter>();
        services.AddHostedService<AppAnalyticsWorker>();
    }
}
