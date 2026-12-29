using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge.Assets;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

internal sealed class SharedAssetFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton<HostingSchemaDefinition>(static _ => SharedAssetStore.Definitions);
        services.AddSingleton<SharedAssetBlobs>();
        services.AddSingleton<SharedAssetStore>();
        services.AddSingleton(sp => new SharedAssetCache(
            sp.GetRequiredService<SharedAssetStore>(),
            sp.GetRequiredService<SharedAssetBlobs>(),
            sp.GetRequiredService<TerraScale.Engine.DocumentEngine>(),
            sp.GetRequiredService<HostingDatabase>(),
            new AppAssetOptions
            {
                CacheDirectory = string.IsNullOrWhiteSpace(config.DataDirectory)
                    ? null
                    : Path.Combine(config.DataDirectory, "shared-asset-cache"),
            }));
        services.AddHostedService(static sp => sp.GetRequiredService<SharedAssetCache>());
        services.AddSingleton<SharedAssetMounts>();
        services.AddSingleton<SharedAssetBlobSweeper>();
        services.AddHostedService<SharedAssetBlobSweepService>();
        services.AddSingleton<SharedAssetService>();
    }
}
