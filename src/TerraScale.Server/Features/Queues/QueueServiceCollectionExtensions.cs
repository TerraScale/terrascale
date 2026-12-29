using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Queues;

namespace TerraScale.Server;

public static class QueueServiceCollectionExtensions
{
    public static IServiceCollection AddTerraScaleQueues(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<QueueAuthority>();
        services.TryAddSingleton<QueueMetricsRecorder>();
        services.TryAddSingleton<QueueMetricsPeerClient>();
        services.TryAddSingleton<QueueMetricsCluster>();
        services.TryAddSingleton<QueueService>();
        services.AddHostedService(static sp => sp.GetRequiredService<QueueAuthority>());
        return services;
    }
}
