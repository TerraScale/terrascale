using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TerraScale.Functions.Runner;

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
        _ = services.AddSingleton(static provider => new LauncherLink(
            provider.GetRequiredService<FunctionsSettings>().SocketPath,
            provider.GetRequiredService<FunctionsSettings>().SocketOwner,
            provider.GetRequiredService<FunctionsSettings>().Production,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<LauncherLink>>()));
        _ = services.AddSingleton<LocalRunnerPool>();
        _ = services.AddSingleton<IRunnerPool>(static provider => provider.GetRequiredService<LocalRunnerPool>());
        _ = services.AddHostedService<FunctionsSupervisor>();
        return services;
    }

    public static RunnerPoolHealth Health(IServiceProvider services) =>
        services.GetService<IRunnerPool>() is { } pool
            ? pool.Health
            : new RunnerPoolHealth(false, false, "functions are switched off on this server", 0, 0, 0, null, null);
}
