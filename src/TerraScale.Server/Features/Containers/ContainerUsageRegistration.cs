namespace TerraScale.Server.Features.Containers;

public static class ContainerUsageRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleContainerUsage() =>
            services.AddTerraScaleContainerUsage(ContainerUsageConfig.FromEnvironment());

        public IServiceCollection AddTerraScaleContainerUsage(ContainerUsageConfig? config)
        {
            if (config is null)
            {
                return services;
            }

            services.AddSingleton(config);
            services.AddSingleton<ContainerUsageStore>();
            return services;
        }
    }
}
