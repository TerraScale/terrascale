namespace TerraScale.Server.Features.Replication;

public static class ReplicationRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleReplication(ServerConfig config)
        {
            var replicationConfig = ReplicationConfig.Load(config);
            services.AddSingleton(replicationConfig);
            services.AddSingleton<PeerAuth>();
            services.AddSingleton<ReplicationWireMetrics>();
            services.AddSingleton<PeerDiscovery>();
            services.AddSingleton<UnreplicatedWaitLimiter>();
            services.AddSingleton<PeerHttpClient>();
            services.AddSingleton<ReplicatedBlobSync>();
            services.AddSingleton<ReplicationCoordinator>();
            services.AddHostedService<ReplicationBackgroundService>();
            return services;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleReplication()
        {
            app.Services.GetRequiredService<ReplicationCoordinator>();
            app.UseMiddleware<ReplicationBookmarkMiddleware>();
            return app;
        }
    }
}
