using System.Globalization;

namespace TerraScale.Server.Features.Webhooks;

public sealed record WebhookConfig(
    bool AllowLoopback,
    int MaxConcurrency,
    TimeSpan Timeout,
    int MaxAttempts,
    TimeSpan BaseRetryDelay,
    TimeSpan PollInterval,
    int MaxPerProject,
    int DeliveryRetentionDays = WebhookConfig.DefaultDeliveryRetentionDays)
{
    public const int DefaultMaxConcurrency = 64;

    public const int DefaultTimeoutSeconds = 10;

    public const int DefaultMaxAttempts = 8;

    public const int DefaultBaseRetrySeconds = 5;

    public const int MinBaseRetrySeconds = 1;

    public const int DefaultPollIntervalMs = 1000;

    public const int MinPollIntervalMs = 100;

    public const int DefaultMaxPerProject = 50;

    public const int DefaultDeliveryRetentionDays = 14;

    public const int MinDeliveryRetentionDays = 1;

    public const string AllowLoopbackVariable = "TS_WEBHOOKS_ALLOW_LOOPBACK";

    public TimeSpan DeliveryRetention => TimeSpan.FromDays(DeliveryRetentionDays);

    public static bool ReadAllowLoopback() => ReadBool(AllowLoopbackVariable);

    public static WebhookConfig Default { get; } = new(
        false,
        DefaultMaxConcurrency,
        TimeSpan.FromSeconds(DefaultTimeoutSeconds),
        DefaultMaxAttempts,
        TimeSpan.FromSeconds(DefaultBaseRetrySeconds),
        TimeSpan.FromMilliseconds(DefaultPollIntervalMs),
        DefaultMaxPerProject,
        DefaultDeliveryRetentionDays);

    public static WebhookConfig FromEnvironment() => new(
        ReadAllowLoopback(),
        Math.Max(1, ReadInt("TS_WEBHOOKS_MAX_CONCURRENCY", DefaultMaxConcurrency)),
        TimeSpan.FromSeconds(Math.Max(1, ReadInt("TS_WEBHOOKS_TIMEOUT_SECONDS", DefaultTimeoutSeconds))),
        Math.Max(1, ReadInt("TS_WEBHOOKS_MAX_ATTEMPTS", DefaultMaxAttempts)),
        TimeSpan.FromSeconds(Math.Max(MinBaseRetrySeconds, ReadInt("TS_WEBHOOKS_BASE_RETRY_SECONDS", DefaultBaseRetrySeconds))),
        TimeSpan.FromMilliseconds(Math.Max(MinPollIntervalMs, ReadInt("TS_WEBHOOKS_POLL_INTERVAL_MS", DefaultPollIntervalMs))),
        Math.Max(1, ReadInt("TS_WEBHOOKS_MAX_PER_PROJECT", DefaultMaxPerProject)),
        Math.Max(MinDeliveryRetentionDays, ReadInt("TS_WEBHOOKS_DELIVERY_RETENTION_DAYS", DefaultDeliveryRetentionDays)));

    private static int ReadInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static bool ReadBool(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim() is { } raw
        && (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1");
}
