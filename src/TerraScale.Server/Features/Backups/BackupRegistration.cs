using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Backups;

public static class BackupRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleBackups()
        {
            services.TryAddSingleton(static sp => BackupConfig.FromEnvironment(sp.GetRequiredService<ServerConfig>()));
            return AddBackupServices(services);
        }

        public IServiceCollection AddTerraScaleBackups(BackupConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddBackupServices(services);
        }
    }

    extension(WebApplication app)
    {
        public async Task<WebApplication> UseTerraScaleBackupsAsync(CancellationToken cancellationToken)
        {
            var initialized = await app.Services.GetRequiredService<BackupService>().InitializeAsync(cancellationToken);
            return initialized switch
            {
                BackupStoreReady => app,
                BackupStorageFailure failure => throw new InvalidOperationException($"Backups failed to initialize: {failure.Message}"),
            };
        }
    }

    private static IServiceCollection AddBackupServices(IServiceCollection services)
    {
        services.TryAddSingleton<BackupStore>();
        services.TryAddSingleton(static sp => new BackupObjectStorage(
            sp.GetRequiredService<S3ObjectClient>(),
            sp.GetRequiredService<S3Config>(),
            sp.GetRequiredService<BackupConfig>(),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<BackupService>();
        services.AddHostedService<BackupSchedulerWorker>();
        return services;
    }
}
