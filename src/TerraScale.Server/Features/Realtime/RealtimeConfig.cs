using System.Globalization;

namespace TerraScale.Server.Features.Realtime;

public sealed record RealtimeConfig(
    TimeSpan HeartbeatInterval,
    int SubscriberBuffer,
    int MaxSubscribers,
    int MaxCatchup)
{
    public const int DefaultHeartbeatSeconds = 15;

    public const int MinHeartbeatSeconds = 1;

    public const int DefaultSubscriberBuffer = 256;

    public const int MinSubscriberBuffer = 8;

    public const int DefaultMaxSubscribers = 10_000;

    public const int DefaultMaxCatchup = 1_000;

    public const int DefaultMaxPerProject = 500;

    public const int DefaultMaxPerCaller = 50;

    public const int DefaultDispatchQueueCapacity = 8_192;

    public const int DefaultHlcScanLimit = 50_000;

    public int MaxPerProject { get; init; } = DefaultMaxPerProject;

    public int MaxPerCaller { get; init; } = DefaultMaxPerCaller;

    public int DashboardReserve { get; init; } = DefaultDashboardReserve(DefaultMaxSubscribers);

    public TimeSpan ReauthorizeInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ShutdownRetry { get; init; } = TimeSpan.FromSeconds(5);

    public int DispatchQueueCapacity { get; init; } = DefaultDispatchQueueCapacity;

    public int HlcScanLimit { get; init; } = DefaultHlcScanLimit;

    public bool EventIdV2 { get; init; }

    public static int DefaultDashboardReserve(int maxSubscribers) => Math.Clamp(maxSubscribers / 10, 0, 500);

    public static RealtimeConfig FromEnvironment()
    {
        var heartbeat = ParseInt(Read("TS_REALTIME_HEARTBEAT_SECONDS"), DefaultHeartbeatSeconds, MinHeartbeatSeconds);
        var buffer = ParseInt(Read("TS_REALTIME_SUBSCRIBER_BUFFER"), DefaultSubscriberBuffer, MinSubscriberBuffer);
        var maxSubscribers = ParseInt(Read("TS_REALTIME_MAX_SUBSCRIBERS"), DefaultMaxSubscribers, 1);
        var maxCatchup = ParseInt(Read("TS_REALTIME_MAX_CATCHUP"), DefaultMaxCatchup, 1);
        return new RealtimeConfig(TimeSpan.FromSeconds(heartbeat), buffer, maxSubscribers, maxCatchup)
        {
            MaxPerProject = ParseInt(Read("TS_REALTIME_MAX_PER_PROJECT"), DefaultMaxPerProject, 1),
            MaxPerCaller = ParseInt(Read("TS_REALTIME_MAX_PER_CALLER"), DefaultMaxPerCaller, 1),
            DashboardReserve = Math.Min(maxSubscribers - 1, ParseInt(Read("TS_REALTIME_DASHBOARD_RESERVE"), DefaultDashboardReserve(maxSubscribers), 0)),
            ReauthorizeInterval = TimeSpan.FromSeconds(ParseInt(Read("TS_REALTIME_REAUTH_SECONDS"), 60, 5)),
            EventIdV2 = string.Equals(Read("TS_REALTIME_EVENT_ID_FORMAT"), "v2", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static string Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : string.Empty;

    private static int ParseInt(string raw, int fallback, int min) =>
        raw.Length > 0 && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
}
