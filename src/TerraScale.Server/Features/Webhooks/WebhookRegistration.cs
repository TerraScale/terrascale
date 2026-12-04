using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TerraScale.Server.Features.Webhooks;

public static class WebhookRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleWebhooks()
        {
            services.TryAddSingleton(static serviceProvider => WebhookConfig.FromEnvironment());
            return AddWebhookServices(services);
        }

        public IServiceCollection AddTerraScaleWebhooks(WebhookConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddWebhookServices(services);
        }
    }

    extension(WebApplication app)
    {
        public async Task<WebApplication> UseTerraScaleWebhooksAsync(CancellationToken cancellationToken)
        {
            var initialized = await app.Services.GetRequiredService<WebhookStore>().InitializeAsync(cancellationToken);
            return initialized switch
            {
                WebhookStoreReady => app,
                WebhookStorageFailure failure => throw new InvalidOperationException($"Webhooks failed to initialize: {failure.Message}"),
            };
        }
    }

    private static IServiceCollection AddWebhookServices(IServiceCollection services)
    {
        services.TryAddSingleton<WebhookSsrfGuard>();
        services.TryAddSingleton<WebhookSigner>();
        services.TryAddSingleton<WebhookStore>();
        services.TryAddSingleton<WebhookDispatcher>();
        services.TryAddSingleton<WebhookEventBridge>();
        services.TryAddSingleton<WebhookService>();
        services.AddHostedService(static sp => sp.GetRequiredService<WebhookDispatcher>());
        services.AddHostedService(static sp => sp.GetRequiredService<WebhookEventBridge>());
        return services;
    }
}
