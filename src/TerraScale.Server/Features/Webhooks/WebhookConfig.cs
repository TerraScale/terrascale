using System.Globalization;

namespace TerraScale.Server.Features.Webhooks;

public sealed record WebhookConfig(
    bool AllowLoopback,
    int MaxConcurrency,
    TimeSpan Timeout,
    int MaxAttempts,
    TimeSpan BaseRetryDelay,
    TimeSpan PollInterval,
    int MaxPerProject)
{
    public const int DefaultMaxConcurrency = 8;

    public const int DefaultTimeoutSeconds = 10;

    public const int DefaultMaxAttempts = 5;

    public const int DefaultBaseRetrySeconds = 5;

    public const int MinBaseRetrySeconds = 1;

    public const int DefaultPollIntervalMs = 1000;

    public const int MinPollIntervalMs = 100;

    public const int DefaultMaxPerProject = 50;

    public static WebhookConfig Default { get; } = new(
        false,
        DefaultMaxConcurrency,
        TimeSpan.FromSeconds(DefaultTimeoutSeconds),
        DefaultMaxAttempts,
        TimeSpan.FromSeconds(DefaultBaseRetrySeconds),
        TimeSpan.FromMilliseconds(DefaultPollIntervalMs),
        DefaultMaxPerProject);

    public static WebhookConfig FromEnvironment() => new(
        ReadBool("TS_WEBHOOKS_ALLOW_LOOPBACK"),
        Math.Max(1, ReadInt("TS_WEBHOOKS_MAX_CONCURRENCY", DefaultMaxConcurrency)),
        TimeSpan.FromSeconds(Math.Max(1, ReadInt("TS_WEBHOOKS_TIMEOUT_SECONDS", DefaultTimeoutSeconds))),
        Math.Max(1, ReadInt("TS_WEBHOOKS_MAX_ATTEMPTS", DefaultMaxAttempts)),
        TimeSpan.FromSeconds(Math.Max(MinBaseRetrySeconds, ReadInt("TS_WEBHOOKS_BASE_RETRY_SECONDS", DefaultBaseRetrySeconds))),
        TimeSpan.FromMilliseconds(Math.Max(MinPollIntervalMs, ReadInt("TS_WEBHOOKS_POLL_INTERVAL_MS", DefaultPollIntervalMs))),
        Math.Max(1, ReadInt("TS_WEBHOOKS_MAX_PER_PROJECT", DefaultMaxPerProject)));

    private static int ReadInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static bool ReadBool(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim() is { } raw
        && (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1");
}
