using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.ContainerDeployments;

internal sealed partial class ContainerLedgerInitializer(ContainerLedger ledger, ILogger<ContainerLedgerInitializer> logger) : IServerInitializer
{
    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        switch (await ledger.InitializeAsync(cancellationToken))
        {
            case LedgerReady:
                break;
            case ContainerError error:
                LedgerUnavailable(error.Message);
                break;
        }

        return new StartupReady();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Container deployments stay disabled: {Reason}")]
    private partial void LedgerUnavailable(string reason);
}

internal sealed partial class ContainerLedgerBackupWorker(ContainerLedger ledger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ledger.BackupAsync(stoppingToken);
        }
    }
}

internal static class ContainerRegistration
{
    internal const string AllowlistVariable = "TS_CONTAINERS_ALLOWLIST";
    internal const string LedgerVariable = "TS_CONTAINERS_LEDGER";

    internal static IServiceCollection AddContainerDeployments(this IServiceCollection services)
    {
        services.AddSingleton(ContainerAuthorityConfig.FromEnvironment());
        services.AddSingleton<RegistryTokenStore>();
        var allowlist = Environment.GetEnvironmentVariable(AllowlistVariable)?.Trim();
        var ledger = Environment.GetEnvironmentVariable(LedgerVariable)?.Trim();
        ContainerRegistry.Register(services, !string.IsNullOrEmpty(allowlist));
        if (string.IsNullOrEmpty(allowlist) && string.IsNullOrEmpty(ledger))
        {
            return services;
        }

        if (string.IsNullOrEmpty(allowlist) || string.IsNullOrEmpty(ledger)
            || !Path.IsPathFullyQualified(allowlist) || !Path.IsPathFullyQualified(ledger)
            || string.Equals(Path.GetFullPath(allowlist), Path.GetFullPath(ledger), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Set both {AllowlistVariable} and {LedgerVariable} to different absolute paths, or neither.");
        }

        services.AddSingleton(new ContainerAllowlist(allowlist));
        services.AddSingleton(provider => new ContainerLedger(
            ledger,
            provider.GetService<TerraScale.Server.Features.Backups.BackupObjectStorage>()));
        services.AddSingleton<IServerInitializer, ContainerLedgerInitializer>();
        services.AddHostedService<ContainerLedgerBackupWorker>();
        services.AddSingleton(static provider => new ContainerReleases(
            provider.GetRequiredService<ContainerAllowlist>(),
            provider.GetRequiredService<ContainerLedger>(),
            provider.GetRequiredService<ServerConfig>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<ContainerRegistry>()));
        return services;
    }
}
