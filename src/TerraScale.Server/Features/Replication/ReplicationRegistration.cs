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
            services.AddSingleton<PeerHttpClient>();
            services.AddSingleton<ReplicatedBlobSync>();
            services.AddSingleton<ReplicationCoordinator>();
            services.AddHostedService<ReplicationBackgroundService>();
            services.ConfigureHttpJsonOptions(options =>
            {
                if (!options.SerializerOptions.TypeInfoResolverChain.Contains(ReplicationJsonContext.Default))
                {
                    options.SerializerOptions.TypeInfoResolverChain.Insert(
                        Math.Min(2, options.SerializerOptions.TypeInfoResolverChain.Count),
                        ReplicationJsonContext.Default);
                }
            });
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
