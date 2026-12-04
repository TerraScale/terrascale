using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Analytics;

namespace TerraScale.Server;

public static class AnalyticsRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleAnalytics()
        {
            services.TryAddSingleton(static sp => AnalyticsConfig.FromEnvironment(sp.GetRequiredService<ServerConfig>()));
            return AddAnalyticsServices(services);
        }

        public IServiceCollection AddTerraScaleAnalytics(AnalyticsConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddAnalyticsServices(services);
        }
    }

    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleAnalytics()
        {
            app.Services.GetRequiredService<AnalyticsStore>();
            app.UseMiddleware<RequestMetricsMiddleware>();
            return app;
        }
    }

    private static IServiceCollection AddAnalyticsServices(IServiceCollection services)
    {
        services.TryAddSingleton<MetricsAggregator>();
        services.TryAddSingleton<AnalyticsStore>();
        services.TryAddSingleton<MetricsFlushWorker>();
        services.AddHostedService(static sp => sp.GetRequiredService<MetricsFlushWorker>());
        return services;
    }
}
