using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TerraScale.Functions.Runner;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Hosting;

public static class FunctionsRegistration
{
    public static IServiceCollection AddTerraScaleFunctions(this IServiceCollection services, FunctionsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _ = services.AddSingleton(settings);
        if (!settings.Enabled)
        {
            return services;
        }

        _ = services.AddSingleton(new RunnerPoolOptions());
        _ = services.AddSingleton<LauncherProcess>();
        _ = services.AddHostedService(static provider => provider.GetRequiredService<LauncherProcess>());
        _ = services.AddSingleton(static provider => Link(provider));
        _ = services.AddSingleton<LocalRunnerPool>();
        _ = services.AddSingleton<IRunnerPool>(static provider => provider.GetRequiredService<LocalRunnerPool>());
        _ = services.AddSingleton<FunctionArtifactChecks>();
        _ = services.AddHostedService<FunctionsSupervisor>();
        return services;
    }

    public static IServiceCollection AddFunctionArtifactCheck<TCheck>(this IServiceCollection services)
        where TCheck : class, IFunctionArtifactCheck =>
        services.AddSingleton<IFunctionArtifactCheck, TCheck>();

    private static LauncherLink Link(IServiceProvider provider)
    {
        var settings = provider.GetRequiredService<FunctionsSettings>();
        var launcher = provider.GetRequiredService<LauncherProcess>();
        var (path, problem) = settings.Socket switch
        {
            SocketFolderReady ready => (ready.SocketPath, (string?)null),
            SocketFolderRefused refused => ((string?)null, refused.Problem),
        };
        return new LauncherLink(path, problem, () => launcher.Problem, settings.Production, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<LauncherLink>>());
    }

    public static RunnerPoolHealth? Health(IServiceProvider services) => services.GetService<IRunnerPool>()?.Health;
}
