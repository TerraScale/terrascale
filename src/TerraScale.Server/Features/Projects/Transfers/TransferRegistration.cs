using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.ContainerDeployments;
using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Features.Projects.Deletion;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

internal static class TransferRegistration
{
    internal static IServiceCollection AddTerraScaleTransfers(this IServiceCollection services)
    {
        services.AddSingleton(ProjectAuthorityCapability.FromEnvironment());
        services.AddSingleton(static sp => TransferTiming.From(sp.GetRequiredService<ServerConfig>()));
        services.AddSingleton<TransferStore>();
        services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<TransferStore>());
        services.AddSingleton<KeyRevokeSchedule>();
        services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<KeyRevokeSchedule>());
        services.AddSingleton<OwnershipFence>();
        services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<OwnershipFence>());
        services.AddHostedService(static sp => sp.GetRequiredService<OwnershipFence>());
        services.AddSingleton<ProjectAuthority>();
        services.AddSingleton<ProjectAuthorityClient>();
        services.AddSingleton<TransferAudit>();
        services.AddSingleton<TransferMail>();
        services.AddSingleton(static sp => new TransferFit(
            sp.GetRequiredService<BillingStore>(),
            sp.GetRequiredService<SystemStore>(),
            sp.GetRequiredService<PlatformProductAccess>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<AppService>(),
            sp.GetService<AppMerchantDirectory>(),
            sp.GetService<ContainerAllowlist>(),
            sp.GetService<AppDomainStore>(),
            sp.GetService<AppAuthClients>(),
            sp.GetService<ContainerRegistry>(),
            sp.GetRequiredService<TransferTiming>().TestStorageLimit));
        services.AddSingleton<TransferCancelWishes>();
        services.AddSingleton<TransferGate>();
        services.AddSingleton<TransferService>();
        services.AddSingleton<TransferSwitch>();
        services.AddHostedService<TransferWorker>();
        services.AddHostedService<ProjectDeletionWorker>();
        services.AddHostedService<LateWriteReverter>();
        services.AddSingleton<InheritedAccess>();
        services.AddHostedService<KeyRevokeWorker>();
        services.AddSingleton<TransferReviewBuilder>();
        services.AddSingleton<ProjectCommands>();
        services.AddSingleton<ProjectRouter>();
        return services;
    }
}
