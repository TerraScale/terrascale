using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Discovery;

public static class CapabilityReport
{
    public static DiscoveryCapabilities Build(ServerConfig config, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(services);
        return new DiscoveryCapabilities(
            Tiering(services),
            Backups(services),
            Realtime(services),
            Webhooks(services),
            Analytics(services),
            Billing(config),
            new OAuthCapability(true, config.Oidc.Issuer, SocialProviders(config)),
            Limits(services),
            Live(services),
            services.GetService<IMailTransport>()?.IsConfigured ?? false);
    }

    private static TieringCapability Tiering(IServiceProvider services)
    {
        var enabled = services.GetService<TieredStorageService>()?.IsEnabled ?? false;
        return new TieringCapability(enabled, enabled ? "managed" : "none");
    }

    private static BackupsCapability Backups(IServiceProvider services)
    {
        var backups = services.GetService<BackupService>();
        return backups is null
            ? new BackupsCapability(false, "none", false, 0, 0)
            : new BackupsCapability(true, "managed", backups.Config.ScheduleEnabled, backups.Config.MaxPerDatabase, backups.Config.MaxBytes);
    }

    private static RealtimeCapability Realtime(IServiceProvider services)
    {
        var hub = services.GetService<ChangeStreamHub>();
        return hub is null
            ? new RealtimeCapability(false, "sse", "v0", 0, 0)
            : new RealtimeCapability(true, "sse", "v0", hub.Config.MaxPerProject, hub.Config.MaxPerCaller);
    }

    private static LiveCapability Live(IServiceProvider services) =>
        services.GetService<LiveCapability>() ?? LiveCapability.Unavailable;

    private static WebhooksCapability Webhooks(IServiceProvider services)
    {
        var webhooks = services.GetService<WebhookService>();
        var config = services.GetService<WebhookConfig>();
        return webhooks is null || config is null
            ? new WebhooksCapability(false, 0, 0, [])
            : new WebhooksCapability(true, config.MaxPerProject, config.MaxAttempts, WebhookEventTypes.Subscribable);
    }

    private static AnalyticsCapability Analytics(IServiceProvider services)
    {
        var config = services.GetService<AnalyticsConfig>();
        return config is null || services.GetService<MetricsAggregator>() is null
            ? new AnalyticsCapability(false, 0, 0, 0)
            : new AnalyticsCapability(
                true,
                (int)config.FlushInterval.TotalSeconds,
                (int)config.MinuteRetention.TotalHours,
                (int)config.HourRetention.TotalDays);
    }

    private static BillingCapability Billing(ServerConfig config)
    {
        var providers = new List<string>(4);
        if (config.Stripe.IsConfigured)
        {
            providers.Add(PaymentProviderIds.Stripe);
        }

        if (config.PaymentProviders.Polar.IsConfigured)
        {
            providers.Add(PaymentProviderIds.Polar);
        }

        if (config.PaymentProviders.InfinitePay.IsConfigured)
        {
            providers.Add(PaymentProviderIds.InfinitePay);
        }

        if (config.PaymentProviders.MercadoPago.IsConfigured)
        {
            providers.Add(PaymentProviderIds.MercadoPago);
        }

        return new BillingCapability(providers.Count > 0, providers.Count > 0 ? providers[0] : PaymentProviderIds.Stripe)
        {
            Providers = providers,
        };
    }

    private static List<string> SocialProviders(ServerConfig config)
    {
        var providers = new List<string>(2);
        if (config.Google.IsConfigured)
        {
            providers.Add("google");
        }

        if (config.GitHub.IsConfigured)
        {
            providers.Add("github");
        }

        return providers;
    }

    private static DiscoveryLimits Limits(IServiceProvider services)
    {
        var security = services.GetService<SecurityConfig>();
        var maxObject = security?.MaxObjectBytes ?? 0;
        return new DiscoveryLimits(maxObject, RequestBodyLimits.GlobalBytes, security?.AuthRateLimitPerMinute ?? 0);
    }
}
