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

internal static class ContainerRegistration
{
    internal const string AllowlistVariable = "TS_CONTAINERS_ALLOWLIST";
    internal const string LedgerVariable = "TS_CONTAINERS_LEDGER";

    internal static IServiceCollection AddContainerDeployments(this IServiceCollection services)
    {
        services.AddSingleton(ContainerAuthorityConfig.FromEnvironment());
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
        services.AddSingleton(new ContainerLedger(ledger));
        services.AddSingleton<IServerInitializer, ContainerLedgerInitializer>();
        services.AddSingleton(static provider => new ContainerReleases(
            provider.GetRequiredService<ContainerAllowlist>(),
            provider.GetRequiredService<ContainerLedger>(),
            provider.GetRequiredService<ServerConfig>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<ContainerRegistry>()));
        return services;
    }
}
