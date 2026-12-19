using Microsoft.Extensions.Hosting;
using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Endpoints;

namespace TerraScale.Docs;

public static class DocsRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleDocs()
        {
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            services.AddSingleton<DocsIndex>();
            services.AddHostedService<DocsWarmupService>();
            return services;
        }
    }

    private sealed class DocsWarmupService(DocsIndex index, IHostApplicationLifetime lifetime) : IHostedService
    {
        private CancellationTokenRegistration _registration;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _registration = lifetime.ApplicationStarted.Register(index.WarmUp);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _registration.Dispose();
            return Task.CompletedTask;
        }
    }
}
