using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Realtime;

namespace TerraScale.Server;

public static class RealtimeRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleRealtime()
        {
            services.TryAddSingleton(static sp => RealtimeConfig.FromEnvironment());
            services.TryAddSingleton<ChangeStreamHub>();
            return services;
        }

        public IServiceCollection AddTerraScaleRealtime(RealtimeConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            services.TryAddSingleton<ChangeStreamHub>();
            return services;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleRealtime()
        {
            app.Services.GetRequiredService<ChangeStreamHub>();
            return app;
        }
    }
}
