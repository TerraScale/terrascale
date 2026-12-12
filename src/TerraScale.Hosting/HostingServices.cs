using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TerraScale.Hosting;

public static class HostingServices
{
    public static IServiceCollection AddApplicationHosting(
        this IServiceCollection services, HostingDatabase database, AppOrigins origins)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(AppRegions.Local);
        services.AddSingleton(database);
        services.AddSingleton(origins);
        services.AddSingleton<HostingSchema>();
        services.AddSingleton<AppCatalog>();
        services.AddSingleton<AppBundles>();
        services.AddSingleton<AppStateStore>();
        services.AddSingleton<AppDocumentStore>();
        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<AppIdentity>();
        services.AddSingleton<WasmRuntime>();
        services.AddSingleton<AppRuntime>();
        services.AddSingleton<AppChanges>();
        services.AddSingleton<AppQuota>();
        services.AddSingleton<AppService>();
        services.TryAddSingleton(AppMerchantDirectory.Disabled);
        services.AddSingleton<PaymentStore>();
        services.AddSingleton<AppPayments>();
        services.AddSingleton<AppWeb>();
        return services;
    }
}
