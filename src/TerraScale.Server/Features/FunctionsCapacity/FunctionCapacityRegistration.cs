using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Functions.Capacity;
using TerraScale.Functions.Hosting;
using TerraScale.Functions.Runner;
using TerraScale.Server.Features.FunctionsCapacity;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server;

public static class FunctionCapacityRegistration
{
    public static IServiceCollection AddFunctionCapacity(this IServiceCollection services)
    {
        services.TryAddSingleton(static provider => CapacityOptions.FromEnvironment(provider.GetRequiredService<FunctionsSettings>().Production));
        services.TryAddSingleton(static provider => new CapacitySettings(provider.GetRequiredService<CapacityOptions>()));
        services.TryAddSingleton(static provider => new FunctionAdmission(provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(static provider => new DatabaseLatency(provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(static provider => new LatencyGuard(provider.GetRequiredService<TimeProvider>())
        {
            WindowLength = provider.GetRequiredService<CapacityOptions>().GuardWindow,
            RestoreInterval = provider.GetRequiredService<CapacityOptions>().GuardRestore,
        });
        services.TryAddSingleton<PressureReader>();
        services.TryAddSingleton(static provider => new CapacityController(
            provider.GetRequiredService<FunctionAdmission>(),
            provider.GetRequiredService<DatabaseLatency>(),
            provider.GetRequiredService<LatencyGuard>(),
            provider.GetRequiredService<CapacitySettings>(),
            provider.GetRequiredService<CapacityOptions>(),
            provider.GetRequiredService<PressureReader>(),
            provider.GetRequiredService<IRunnerPool>(),
            provider.GetRequiredService<LauncherLink>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<CapacityController>>()));
        services.TryAddSingleton<DatabaseLatencySampler>();
        services.TryAddSingleton<CapacityTestRunner>();
        services.AddSingleton<IFunctionAdmission>(static provider => Enabled(provider)
            ? provider.GetRequiredService<FunctionAdmission>()
            : new SwitchedOffAdmission());
        services.AddSingleton<Microsoft.AspNetCore.Routing.MatcherPolicy, CapacityTestRouting>();
        services.AddSingleton<IHostedService>(static provider => Enabled(provider)
            ? provider.GetRequiredService<CapacityController>()
            : new IdleService());
        services.AddSingleton<IHostedService>(static provider => Enabled(provider)
            ? provider.GetRequiredService<DatabaseLatencySampler>()
            : new IdleService());
        return services;
    }

    public static FunctionCapacityReport? Report(IServiceProvider services) =>
        Enabled(services) && services.GetService<CapacityController>() is { } controller ? controller.Report() : null;

    internal static bool Enabled(IServiceProvider services) => services.GetRequiredService<FunctionsSettings>().Enabled;

    private sealed class SwitchedOffAdmission : IFunctionAdmission
    {
        public ValueTask<AdmissionOutcome> AdmitAsync(AdmissionRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AdmissionOutcome>(new AdmissionUnavailable(AdmissionUnavailableReason.FunctionsOff, TimeSpan.FromMinutes(5)));
    }

    private sealed class IdleService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
