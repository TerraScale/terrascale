using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Ui.Runtime;

namespace TerraScale.Ui;

public static class UiRegistration
{
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(5);

    private static SocketsHttpHandler CookielessHandler() => new()
    {
        UseCookies = false,
        MaxConnectionsPerServer = 64,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.None,
    };

    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleUi(DashboardOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (services.Any(static descriptor => descriptor.ServiceType == typeof(DashboardSdkFactory)))
            {
                return services;
            }

            services.TryAddSingleton(options);
            services.TryAddSingleton(TimeProvider.System);
            services.AddHttpClient(DashboardSdkFactory.HttpClientName, client => client.Timeout = ApiTimeout)
                .ConfigurePrimaryHttpMessageHandler(CookielessHandler);
            services.AddHttpClient(DashboardSdkFactory.UploadHttpClientName, client => client.Timeout = UploadTimeout)
                .ConfigurePrimaryHttpMessageHandler(CookielessHandler);
            services.TryAddSingleton<DashboardSdkFactory>();
            services.TryAddSingleton<DashboardSession>();
            services.TryAddSingleton<DashboardAssets>();
            services.TryAddSingleton<PlatformLoginPage>();
            return services;
        }
    }
}
