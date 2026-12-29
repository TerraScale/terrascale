namespace TerraScale.Server.Features.Discovery;

public sealed record DiscoveryDocument(
    string Service,
    string Region,
    string Node,
    string PublicUrl,
    IReadOnlyList<RegionPeer> Regions,
    DiscoveryEndpoints Endpoints,
    DiscoveryCapabilities Capabilities,
    IReadOnlyList<string> Warnings);

public sealed record DiscoveryCapabilities(
    TieringCapability Tiering,
    BackupsCapability Backups,
    RealtimeCapability Realtime,
    WebhooksCapability Webhooks,
    AnalyticsCapability Analytics,
    BillingCapability Billing,
    OAuthCapability OAuth,
    DiscoveryLimits Limits,
    LiveCapability? Live = null,
    bool Email = false)
{
    public KeyAccessCapability? Keys { get; init; }
}

public sealed record KeyAccessCapability(bool TenantLimits)
{
    public bool AppScopes { get; init; }
}

public sealed record TieringCapability(bool Enabled, string ColdStore);

public sealed record BackupsCapability(bool Enabled, string Storage, bool Scheduled, int MaxPerDatabase, long MaxBytes);

public sealed record RealtimeCapability(bool Enabled, string Transport, string EventIdFormat, int MaxPerProject, int MaxPerCaller);

public sealed record LiveCapability(
    bool Enabled,
    string Protocol,
    int MaxQueriesPerStream,
    int MaxRowsPerQuery,
    IReadOnlyList<string> Formats,
    string Consistency)
{
    public const string DefaultProtocol = "ts-live/1";

    public const string DefaultConsistency = "database-snapshot";

    public static IReadOnlyList<string> DefaultFormats { get; } = ["json", "datastar"];

    public static LiveCapability Unavailable { get; } = new(false, DefaultProtocol, 0, 0, DefaultFormats, DefaultConsistency);
}

public sealed record WebhooksCapability(bool Enabled, int MaxPerProject, int MaxAttempts, IReadOnlyList<string> Events);

public sealed record AnalyticsCapability(bool Enabled, int FlushIntervalSeconds, int MinuteRetentionHours, int HourRetentionDays);

public sealed record BillingCapability(bool Enabled, string Provider)
{
    public IReadOnlyList<string>? Providers { get; init; }
}

public sealed record OAuthCapability(bool Enabled, string Issuer, IReadOnlyList<string> SocialProviders);

public sealed record DiscoveryLimits(long MaxObjectBytes, long MaxRequestBodyBytes, int AuthRateLimitPerMinute);
