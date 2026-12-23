using System.Globalization;

namespace TerraScale.Server.Features.Analytics;

public sealed record AnalyticsConfig(
    string DatabasePath,
    string Node,
    string Region,
    TimeSpan FlushInterval,
    TimeSpan MinuteRetention,
    TimeSpan HourRetention,
    int MaxInflightBuckets)
{
    public const string DatabaseFileName = "_metrics.db";

    public const int DefaultFlushIntervalSeconds = 15;

    public const int MinFlushIntervalSeconds = 1;

    public const int DefaultMinuteRetentionHours = 48;

    public const int DefaultHourRetentionDays = 90;

    public const int DefaultMaxInflightBuckets = 50_000;

    public const int MinInflightBuckets = 16;

    public static readonly TimeSpan ClusterHourRetention = TimeSpan.FromDays(8);

    public static readonly TimeSpan ClusterDayRetention = TimeSpan.FromDays(32);

    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    public TimeSpan PublishGrace => FlushInterval + FlushInterval + TimeSpan.FromSeconds(30);

    public TimeSpan UsageAlertInterval { get; init; } = TimeSpan.FromMinutes(2);

    public static AnalyticsConfig FromEnvironment(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var flush = ParseInt(Read("TS_METRICS_FLUSH_INTERVAL_SECONDS"), DefaultFlushIntervalSeconds, MinFlushIntervalSeconds);
        var minuteHours = ParseInt(Read("TS_METRICS_1M_RETENTION_HOURS"), DefaultMinuteRetentionHours, 1);
        var hourDays = ParseInt(Read("TS_METRICS_1H_RETENTION_DAYS"), DefaultHourRetentionDays, 1);
        var maxBuckets = ParseInt(Read("TS_METRICS_MAX_INFLIGHT_BUCKETS"), DefaultMaxInflightBuckets, MinInflightBuckets);
        return new AnalyticsConfig(
            Path.Combine(server.DataDirectory, DatabaseFileName),
            server.Node,
            server.Region,
            TimeSpan.FromSeconds(flush),
            TimeSpan.FromHours(minuteHours),
            TimeSpan.FromDays(hourDays),
            maxBuckets)
        {
            UsageAlertInterval = TimeSpan.FromSeconds(ParseInt(Read("TS_USAGE_ALERT_INTERVAL_SECONDS"), 120, 1)),
        };
    }

    private static string Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : string.Empty;

    private static int ParseInt(string raw, int fallback, int min) =>
        raw.Length > 0 && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
}
