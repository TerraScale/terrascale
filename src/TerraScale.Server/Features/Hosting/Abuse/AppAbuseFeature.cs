using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Abuse;

internal sealed class AppAbuseFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppSuspensionStore.Definitions);
        services.TryAddSingleton<AppSuspensionStore>();
        services.TryAddSingleton<AppEmailGate>();
        services.TryAddSingleton<AppAbuseLimits>();
        services.TryAddSingleton<AppAbuseAccounts>();
    }
}
