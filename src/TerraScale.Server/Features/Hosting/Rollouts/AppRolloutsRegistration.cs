using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rollouts;

internal sealed class AppRolloutSchemaInitializer(HostingSchema schema, AppRolloutStore store) : IServerInitializer
{
    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        var baseReady = await schema.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (baseReady is HostingError baseError)
        {
            return new StartupFailed("Application hosting", baseError.Message);
        }

        return await store.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false) switch
        {
            HostingSuccess => new StartupReady(),
            HostingError error => new StartupFailed("Application rollouts", error.Message),
        };
    }
}

internal sealed class AppRolloutsFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<AppRolloutStore>();
        services.TryAddSingleton<PreviewDataService>();
        services.TryAddSingleton<PreviewForkCleanup>();
        services.TryAddSingleton<CleanupPreviewData>(sp => sp.GetRequiredService<PreviewForkCleanup>().ReleaseAsync);
        services.TryAddSingleton<AppRolloutCache>();
        services.TryAddSingleton<AppRolloutService>();
        services.TryAddSingleton<AppCallWindowTracker>();
        services.TryAddSingleton<IRolloutPeerStatsClient, HttpRolloutPeerStatsClient>();
        services.TryAddSingleton<AppAutoRollbackEvaluator>();
        services.TryAddSingleton<AppReleaseSelector>();
        services.TryAddSingleton<AppAutoRollbackObserver>();
        services.TryAddSingleton<AppPreviewEdgeStage>();
        services.AddSingleton<IServerInitializer, AppRolloutSchemaInitializer>();
        services.AddHostedService<AppRolloutWorker>();
    }
}
