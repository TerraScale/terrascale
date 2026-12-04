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

    public static RealtimeConfig FromEnvironment()
    {
        var heartbeat = ParseInt(Read("TS_REALTIME_HEARTBEAT_SECONDS"), DefaultHeartbeatSeconds, MinHeartbeatSeconds);
        var buffer = ParseInt(Read("TS_REALTIME_SUBSCRIBER_BUFFER"), DefaultSubscriberBuffer, MinSubscriberBuffer);
        var maxSubscribers = ParseInt(Read("TS_REALTIME_MAX_SUBSCRIBERS"), DefaultMaxSubscribers, 1);
        var maxCatchup = ParseInt(Read("TS_REALTIME_MAX_CATCHUP"), DefaultMaxCatchup, 1);
        return new RealtimeConfig(TimeSpan.FromSeconds(heartbeat), buffer, maxSubscribers, maxCatchup);
    }

    private static string Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : string.Empty;

    private static int ParseInt(string raw, int fallback, int min) =>
        raw.Length > 0 && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
}
