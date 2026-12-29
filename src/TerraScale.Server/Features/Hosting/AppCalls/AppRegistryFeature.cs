using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Hosting.Edge;

namespace TerraScale.Server.Features.Hosting.AppCalls;

internal sealed class AppRegistryFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton<HostingSchemaDefinition>(static _ => DescribeManifestStore.Definitions);
        services.TryAddSingleton<DescribeManifestStore>();
        services.TryAddSingleton<DescribeManifest>();
        services.TryAddSingleton<AppRegistry>(static sp => new AppRegistry(
            sp.GetRequiredService<AppReleaseStore>(),
            sp.GetRequiredService<AppReleaseCache>(),
            sp.GetRequiredService<DescribeManifestStore>(),
            sp.GetRequiredService<IAppReleaseSelector>().SelectAsync,
            sp.GetRequiredService<FeatureGateStore>(),
            sp.GetRequiredService<ResolveAppLimits>(),
            sp.GetRequiredService<AppOrigins>(),
            sp.GetRequiredService<DocumentEngine>(),
            sp.GetRequiredService<HostingDatabase>(),
            sp.GetRequiredService<TimeProvider>()));
    }
}
