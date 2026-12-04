namespace TerraScale.Server.Infrastructure.ObjectStorage;

public static class ObjectStorageRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleObjectStorage() =>
            services.AddTerraScaleObjectStorage(S3Config.FromEnvironment());

        public IServiceCollection AddTerraScaleObjectStorage(S3Config config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.AddSingleton(config);
            services.AddSingleton(static sp => new S3ObjectClient(sp.GetRequiredService<S3Config>(), sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<SqliteSnapshotCodec>();
            services.AddSingleton<S3HealthProbe>();
            return services;
        }
    }
}
