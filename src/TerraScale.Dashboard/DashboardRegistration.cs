using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard;

public static class DashboardRegistration
{
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(5);

    private static SocketsHttpHandler CookielessHandler() => new() { UseCookies = false };

    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleDashboard(DashboardOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            services.AddSingleton(options);
            services.TryAddSingleton(TimeProvider.System);
            services.AddHttpClient(DashboardSdkFactory.HttpClientName, client => client.Timeout = ApiTimeout)
                .ConfigurePrimaryHttpMessageHandler(CookielessHandler);
            services.AddHttpClient(DashboardSdkFactory.UploadHttpClientName, client => client.Timeout = UploadTimeout)
                .ConfigurePrimaryHttpMessageHandler(CookielessHandler);
            services.AddSingleton<DashboardSdkFactory>();
            services.AddSingleton<DashboardSession>();
            services.AddSingleton<DashboardLiveFeed>();
            services.AddSingleton<DashboardTabScopes>();
            services.AddSingleton<DashboardAssets>();
            services.AddSingleton<Pages.Landing.LandingHealthCache>();
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            return services;
        }
    }
}
