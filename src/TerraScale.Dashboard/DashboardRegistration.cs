using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard;

public static class DashboardRegistration
{
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleDashboard(DashboardOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            services.AddSingleton(options);
            services.TryAddSingleton(TimeProvider.System);
            services.AddHttpClient(DashboardSdkFactory.HttpClientName, client => client.Timeout = ApiTimeout);
            services.AddSingleton<DashboardSdkFactory>();
            services.AddSingleton<DashboardSession>();
            services.AddSingleton<DashboardLiveFeed>();
            services.AddSingleton<DashboardTabScopes>();
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            return services;
        }
    }
}
