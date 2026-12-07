using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Health.Models;

public static class HealthRoutes
{
    public const string Key = "health";

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, string> PeerTones = new(StringComparer.Ordinal)
    {
        [RegionStatuses.Healthy] = DashboardTones.Ok,
        [RegionStatuses.Pending] = DashboardTones.Warn,
        [RegionStatuses.Unreachable] = DashboardTones.Danger,
    };

    public static string PeerTone(string status) => PeerTones.TryGetValue(status, out var tone) ? tone : DashboardTones.Muted;

    public static string StatusTone(HealthResponse? response) =>
        response is null ? DashboardTones.Danger
        : string.Equals(response.Status, "ok", StringComparison.OrdinalIgnoreCase) || string.Equals(response.Status, "healthy", StringComparison.OrdinalIgnoreCase) || string.Equals(response.Status, "ready", StringComparison.OrdinalIgnoreCase)
            ? DashboardTones.Ok
            : DashboardTones.Warn;

    public static IReadOnlyList<CapabilityRow> CapabilityRows(DiscoveryCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var tiering = capabilities.Tiering;
        var backups = capabilities.Backups;
        var realtime = capabilities.Realtime;
        var webhooks = capabilities.Webhooks;
        var analytics = capabilities.Analytics;
        var billing = capabilities.Billing;
        var oauth = capabilities.OAuth;
        var limits = capabilities.Limits;
        return
        [
            new("Tiering", tiering.Enabled, $"Cold store: {Text(tiering.ColdStore)}"),
            new(
                "Backups",
                backups.Enabled,
                $"{Text(backups.Storage)} · {(backups.Scheduled ? "scheduled" : "manual only")} · up to {backups.MaxPerDatabase.ToString(CultureInfo.InvariantCulture)} per database, {DashboardFormat.Bytes(backups.MaxBytes)} each"),
            new(
                "Realtime",
                realtime.Enabled,
                $"{Text(realtime.Transport)} · {realtime.MaxPerProject.ToString(CultureInfo.InvariantCulture)} subscriptions per project, {realtime.MaxPerCaller.ToString(CultureInfo.InvariantCulture)} per caller"),
            new(
                "Webhooks",
                webhooks.Enabled,
                $"{webhooks.MaxPerProject.ToString(CultureInfo.InvariantCulture)} per project · {webhooks.MaxAttempts.ToString(CultureInfo.InvariantCulture)} attempts · {webhooks.Events.Count.ToString(CultureInfo.InvariantCulture)} event types"),
            new(
                "Analytics",
                analytics.Enabled,
                $"Flush every {analytics.FlushIntervalSeconds.ToString(CultureInfo.InvariantCulture)}s · minutes kept {analytics.MinuteRetentionHours.ToString(CultureInfo.InvariantCulture)}h · hours kept {analytics.HourRetentionDays.ToString(CultureInfo.InvariantCulture)}d"),
            new("Billing", billing.Enabled, $"Provider: {Text(billing.Provider)}"),
            new(
                "OAuth",
                oauth.Enabled,
                oauth.SocialProviders.Count > 0 ? $"Issuer {Text(oauth.Issuer)} · social: {string.Join(", ", oauth.SocialProviders)}" : $"Issuer {Text(oauth.Issuer)} · no social providers"),
            new(
                "Limits",
                null,
                $"Objects up to {DashboardFormat.Bytes(limits.MaxObjectBytes)} · request bodies up to {DashboardFormat.Bytes(limits.MaxRequestBodyBytes)} · {limits.AuthRateLimitPerMinute.ToString(CultureInfo.InvariantCulture)} auth requests per minute"),
        ];
    }

    private static string Text(string? value) => value is { Length: > 0 } ? value : "none";
}
