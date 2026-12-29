using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Channels;

namespace TerraScale.Server;

public static class ChannelsServiceCollectionExtensions
{
    public static IServiceCollection AddTerraScaleChannels(this IServiceCollection services) =>
        services.AddTerraScaleChannels(ChannelsConfig.FromEnvironment());

    public static IServiceCollection AddTerraScaleChannels(this IServiceCollection services, ChannelsConfig config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.TryAddSingleton(config);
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
