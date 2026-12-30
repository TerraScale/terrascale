using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Analytics;
using TerraScale.Server.Features.Hosting.Observe.CustomMetrics;
using TerraScale.Server.Features.Hosting.Observe.Traces;

namespace TerraScale.Server.Features.Hosting.Observe;

internal sealed class ObserveTelemetryFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton(AppTraceConfig.FromEnvironment(config));
        services.AddSingleton<AppTraceRecorder>();
        services.AddSingleton<AppTraceStore>();
        services.AddSingleton<AppTracePeerClient>();
        services.AddSingleton<AppTraceCluster>();
        services.AddHostedService<AppTraceWorker>();

        services.AddSingleton(CustomMetricsConfig.FromEnvironment(config));
        services.AddSingleton(static sp => new CustomMetricsAggregator(
            sp.GetRequiredService<CustomMetricsConfig>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<AppLogStream>()));
        services.AddSingleton<CustomMetricsStore>();
        services.AddSingleton<CustomMetricsPeerClient>();
        services.AddSingleton<CustomMetricsCluster>();
        services.AddHostedService<CustomMetricsWorker>();

        services.AddSingleton(static sp => new TelemetryModule(
            sp.GetRequiredService<CustomMetricsAggregator>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<IAppTelemetryErrorSink>(),
            sp.GetService<IAppAnalyticsSink>(),
            sp.GetService<IAppTelemetryEventSink>()));
    }
}
