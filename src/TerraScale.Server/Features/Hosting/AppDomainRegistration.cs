using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal static class AppDomainRegistration
{
    internal static IServiceCollection AddAppDomains(this IServiceCollection services)
    {
        services.AddSingleton<AppDomainStore>();
        services.AddSingleton<IServerInitializer>(static provider => provider.GetRequiredService<AppDomainStore>());
        services.AddSingleton<AppDomainRoutes>();
        services.AddHostedService(static provider => provider.GetRequiredService<AppDomainRoutes>());
        services.TryAddSingleton<AppDomainTxtLookup>(static provider => AppDomainDns.Create(provider.GetRequiredService<IHttpClientFactory>()));
        services.TryAddSingleton(AppDomainCertificates.NotManaged);
        services.AddSingleton<AppDomainService>();
        return services;
    }
}
