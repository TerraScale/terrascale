using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

internal sealed class AppSymbolsFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        _ = config;
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppSymbolStore.Definitions);
        services.AddSingleton<AppSymbolStore>();
        services.AddSingleton<AppSymbolicator>();
    }
}
