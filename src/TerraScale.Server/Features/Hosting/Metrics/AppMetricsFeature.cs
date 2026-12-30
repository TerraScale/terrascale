using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Features.Hosting.Observe;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed class AppMetricsFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton(AppMetricsConfig.FromEnvironment(config));
        services.AddSingleton<AppMetricsAggregator>();
        services.AddSingleton<AppMetricsObserver>();
        services.AddSingleton<AppMetricsStore>();
        services.AddSingleton<AppAlertRuleStore>();
        services.AddSingleton<AppAlertStateStore>();
        services.AddSingleton<IAppAlertStateStore>(static sp => sp.GetRequiredService<AppAlertStateStore>());
        services.AddSingleton<AppMetricsPeerClient>();
        services.AddSingleton<AppMetricsCluster>();
        services.AddSingleton<FirstPaintReads>();
        services.AddSingleton<IAppAlertSink, AppAlertNotifier>();
        services.AddSingleton<AppAlertEvaluator>();
        services.AddHostedService<AppMetricsWorker>();
    }
}
