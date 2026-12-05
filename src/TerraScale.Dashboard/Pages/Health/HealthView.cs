using System.Globalization;
using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Health;

public sealed record DiscoveryLink(string Name, string Path, string? Advertised, string Description);

public sealed record CapabilityRow(string Name, bool? Enabled, string Detail);

public sealed record HealthTabModel(
    DashboardOptions Options,
    HealthResponse? Health,
    DashboardError? HealthError,
    HealthResponse? Readiness,
    DashboardError? ReadinessError,
    DiscoveryResponse? Discovery,
    DashboardError? DiscoveryError,
    IReadOnlyList<RegionPeer> Regions,
    DashboardError? RegionsError,
    string LiveLabel)
{
    public string Node => Health?.Node ?? Discovery?.Node ?? Options.Node;

    public string Region => Health?.Region ?? Discovery?.Region ?? Options.Region;

    public int HealthyRegions => Regions.Count(static peer => peer.IsHealthy);

    public bool IsThisNode(RegionPeer peer) =>
        peer is not null && (string.Equals(peer.Name, Options.Node, StringComparison.Ordinal) || string.Equals(peer.Name, Health?.Node, StringComparison.Ordinal));

    public IReadOnlyList<CapabilityRow> Capabilities =>
        Discovery?.Capabilities is { } capabilities ? HealthView.CapabilityRows(capabilities) : [];

    public IReadOnlyList<DiscoveryLink> Links =>
    [
        new("OpenAPI reference", DashboardUrls.ApiDocs, Discovery?.Endpoints.Docs, "Interactive Scalar reference for every REST endpoint."),
        new("OpenAPI document", "/openapi/terrascale.json", Discovery?.Endpoints.OpenApi, "Machine-readable OpenAPI description."),
        new("OpenID configuration", "/.well-known/openid-configuration", Discovery?.Endpoints.OpenidConfiguration, "OIDC discovery for Sign in with TerraScale."),
        new("JSON Web Key Set", "/.well-known/jwks.json", Discovery?.Endpoints.Jwks, "Public keys that verify TerraScale ID tokens."),
        new("Health", "/health", null, "Liveness of this node."),
        new("Readiness", "/ready", null, "Readiness of this node to serve traffic."),
        new("Discovery", "/discovery", Discovery?.Endpoints.Discovery, "Region, node and endpoint discovery document."),
        new("Regions", "/regions", Discovery?.Endpoints.Regions, "Peer regions with live replication sync state."),
    ];
}

public static class HealthView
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

    public static DatastarResponse Fragment(DashboardTabScope scope, DashboardOptions options, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, options, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var discovery = scope.Client.Discovery;
        var healthTask = discovery.GetHealthAsync(cancellationToken);
        var readinessTask = discovery.GetReadinessAsync(cancellationToken);
        var documentTask = discovery.GetDiscoveryAsync(cancellationToken);
        var regionsTask = discovery.ListRegionsAsync(cancellationToken);
        await Task.WhenAll(healthTask, readinessTask, documentTask, regionsTask);
        var (health, healthError) = HealthOf(await healthTask);
        var (readiness, readinessError) = ReadinessOf(await readinessTask);
        var (document, documentError) = DiscoveryOf(await documentTask);
        var (regions, regionsError) = RegionsOf(await regionsTask);
        var model = new HealthTabModel(
            options,
            health,
            healthError,
            readiness,
            readinessError,
            document,
            documentError,
            regions.Count > 0 ? regions : document?.Regions ?? [],
            regionsError,
            ConsoleActions.LiveLabel(null, now));
        await DashboardResponses.PatchTabAsync<HealthTab>(writer, DashboardResponses.Parameters((nameof(HealthTab.Model), model)), cancellationToken);
    }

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

    private static (HealthResponse? Health, DashboardError? Error) HealthOf(GetHealthOutcome outcome) => outcome switch
    {
        HealthResponse health => (health, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (HealthResponse? Health, DashboardError? Error) ReadinessOf(GetReadinessOutcome outcome) => outcome switch
    {
        HealthResponse health => (health, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (DiscoveryResponse? Discovery, DashboardError? Error) DiscoveryOf(GetDiscoveryOutcome outcome) => outcome switch
    {
        DiscoveryResponse discovery => (discovery, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<RegionPeer> Regions, DashboardError? Error) RegionsOf(ListRegionsOutcome outcome) => outcome switch
    {
        IReadOnlyList<RegionPeer> regions => (regions, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
