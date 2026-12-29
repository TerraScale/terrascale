using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Features.Hosting.Observe;
using TerraScale.Server.Features.Hosting.Observe.Analytics;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed class AppErrorFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton(AppErrorConfig.FromEnvironment(config));
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppErrorIssueStore.Definitions);
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppErrorAlertRuleStore.Definitions);
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppErrorAlertStateStore.Definitions);
        services.AddSingleton<ErrorSink>();
        services.AddSingleton<IAppBrowserErrorSink>(static sp => sp.GetRequiredService<ErrorSink>());
        services.AddSingleton<IAppTelemetryErrorSink>(static sp => sp.GetRequiredService<ErrorSink>());
        services.AddSingleton<AppErrorSymbolicationService>();
        services.AddSingleton<AppErrorStore>();
        services.AddSingleton<AppErrorIssueStore>();
        services.AddSingleton<AppErrorAlertRuleStore>();
        services.AddSingleton<AppErrorAlertStateStore>();
        services.AddSingleton<AppErrorPeerClient>();
        services.AddSingleton<AppErrorCluster>();
        services.AddSingleton<AppErrorAlertEvaluator>();
        services.AddSingleton<AppErrorWorker>();
        services.AddHostedService(static sp => sp.GetRequiredService<AppErrorWorker>());
    }
}
