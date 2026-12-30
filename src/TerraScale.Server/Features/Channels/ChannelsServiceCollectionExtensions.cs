using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Channels;
using TerraScale.Server.Features.Memory;

namespace TerraScale.Server;

public static class ChannelsServiceCollectionExtensions
{
    public static IServiceCollection AddTerraScaleChannels(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ChannelsConfig.FromEnvironment(sp.GetService<MemoryMarks>() ?? MemoryMarks.FromEnvironment()));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ChannelTicketStore>();
        services.TryAddSingleton<ChannelHub>(static sp => new ChannelHub(
            sp.GetRequiredService<ChannelsConfig>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ChannelHub>>(),
            sp.GetService<NATS.Client.Core.INatsConnection>(),
            sp.GetService<TerraScale.Server.Features.Analytics.MetricsAggregator>(),
            sp.GetService<IHostApplicationLifetime>(),
            sp.GetService<DatabaseMemoryGuard>(),
            sp.GetService<TerraScale.Engine.DocumentEngine>()));
        if (ChannelsConfig.FromEnvironment().Enabled)
        {
            services.AddHostedService(static sp => sp.GetRequiredService<ChannelHub>());
        }
        else
        {
            ChannelsOffRouting.Register(services);
        }

        return services;
    }

    public static IServiceCollection AddTerraScaleChannels(this IServiceCollection services, ChannelsConfig config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.TryAddSingleton(config);
        services.TryAddSingleton<ChannelTicketStore>();
        if (config.Enabled)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ChannelHub>();
            services.AddHostedService(static sp => sp.GetRequiredService<ChannelHub>());
        }
        else
        {
            ChannelsOffRouting.Register(services);
        }

        return services;
    }
}
