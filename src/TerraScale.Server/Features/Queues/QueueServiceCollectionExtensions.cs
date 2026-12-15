using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Queues;

namespace TerraScale.Server;

public static class QueueServiceCollectionExtensions
{
    public static IServiceCollection AddTerraScaleQueues(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<QueueAuthority>();
        services.TryAddSingleton<QueueJetStreamBroker>();
        services.TryAddSingleton<QueueService>();
        services.AddHostedService(static sp => sp.GetRequiredService<QueueJetStreamBroker>());
        return services;
    }
}
