using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public static class TieredStorageRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleTiering()
        {
            services.TryAddSingleton(static sp => TieredStorageConfig.FromEnvironment(sp.GetRequiredService<S3Config>()));
            return AddTieringServices(services);
        }

        public IServiceCollection AddTerraScaleTiering(TieredStorageConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddTieringServices(services);
        }
    }

    extension(WebApplication app)
    {
        public async Task<WebApplication> UseTerraScaleTieringAsync(CancellationToken cancellationToken)
        {
            var initialized = await app.Services.GetRequiredService<TieredStorageService>().InitializeAsync(cancellationToken);
            return initialized switch
            {
                TierStateSaved => app,
                TierStorageFailure failure => throw new InvalidOperationException($"Tiered storage failed to initialize: {failure.Message}"),
            };
        }
    }

    private static IServiceCollection AddTieringServices(IServiceCollection services)
    {
        services.TryAddSingleton<BackupStore>();
        services.TryAddSingleton<TieredStorageStore>();
        services.TryAddSingleton<PendingS3TaskStore>();
        services.TryAddSingleton<LiveDatabasePin>();
        services.TryAddSingleton<TieredStorageService>();
        services.TryAddSingleton<TieredBlobStore>();
        services.AddHostedService<TieredEvictionWorker>();
        return services;
    }
}
