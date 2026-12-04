namespace TerraScale.Server.Features.Auth;

public static class AuthRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleAuthCleanup()
        {
            services.AddSingleton(AuthHardeningConfig.FromEnvironment());
            services.AddSingleton<AuthCleanupWorker>();
            services.AddHostedService(static provider => provider.GetRequiredService<AuthCleanupWorker>());
            return services;
        }
    }
}
