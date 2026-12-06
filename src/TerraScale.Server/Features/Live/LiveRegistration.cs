using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Discovery;
using TerraScale.Server.Features.Live;

namespace TerraScale.Server;

public static class LiveRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleLive() => services.AddTerraScaleLive(LiveConfig.FromEnvironment());

        public IServiceCollection AddTerraScaleLive(LiveConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            services.TryAddSingleton(static sp => Capability(sp.GetRequiredService<LiveConfig>()));
            services.TryAddSingleton<LiveRegistry>();
            services.TryAddSingleton<LiveUsageMeter>();
            services.TryAddSingleton<LiveGateway>();
            return services;
        }
    }

    private static LiveCapability Capability(LiveConfig config) => new(
        config.Enabled,
        LiveCapability.DefaultProtocol,
        config.Enabled ? config.MaxQueriesPerStream : 0,
        config.Enabled ? config.MaxRowsPerQuery : 0,
        LiveCapability.DefaultFormats,
        LiveCapability.DefaultConsistency);
}
