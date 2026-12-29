using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal sealed class AppFleetFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton<AppFleetCatalog>();
        services.AddSingleton<AppFleetWasmLoadProvider>(static sp =>
        {
            var executor = sp.GetRequiredService<AppExecutor>();
            return () => (executor.ActiveThreads, executor.QueuedCount);
        });
        services.AddSingleton<AppFleetService>();
        services.AddSingleton<ProjectAppsMetricsCluster>();
    }
}
