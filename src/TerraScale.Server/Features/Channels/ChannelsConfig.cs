using System.Globalization;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelsConfig
{
    public const int FrameBytes = 64 * 1024;

    public bool Enabled { get; init; }

    public int MaxFrameBytes { get; init; } = FrameBytes;

    public int MaxConnections { get; init; } = 10_000;

    public int MaxSubscriptionsPerConnection { get; init; } = 100;

    public int MaxChannelsPerDatabase { get; init; } = 1_000;

    public int MaxChannels { get; init; } = 100_000;

    public int MaxPresencePerChannel { get; init; } = 256;

    public int MaxPresenceDataBytes { get; init; } = 4_096;

    public int SendQueueFrames { get; init; } = 256;

    public int RelayQueueMessages { get; init; } = 16_384;

    public int InboundMessagesPerSecond { get; init; } = 50;

    public int InboundBurst { get; init; } = 100;

    public TimeSpan PresenceRefresh { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan PresenceTtl { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan IdleChannelRetention { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan ReauthorizeInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public string SubjectPrefix { get; init; } = "terrascale.channels";

    public static ChannelsConfig FromEnvironment()
    {
        var refresh = ParseInt("TS_CHANNELS_PRESENCE_REFRESH_SECONDS", 10, 1);
        return new ChannelsConfig
        {
            Enabled = ParseBool("TS_CHANNELS_ENABLED"),
            MaxConnections = ParseInt("TS_CHANNELS_MAX_CONNECTIONS", 10_000, 1),
            MaxSubscriptionsPerConnection = ParseInt("TS_CHANNELS_MAX_SUBSCRIPTIONS", 100, 1),
            MaxChannelsPerDatabase = ParseInt("TS_CHANNELS_MAX_PER_DATABASE", 1_000, 1),
            MaxChannels = ParseInt("TS_CHANNELS_MAX_CHANNELS", 100_000, 1),
            MaxPresencePerChannel = ParseInt("TS_CHANNELS_MAX_PRESENCE", 256, 1),
            SendQueueFrames = ParseInt("TS_CHANNELS_SEND_QUEUE", 256, 8),
            InboundMessagesPerSecond = ParseInt("TS_CHANNELS_INBOUND_RATE", 50, 1),
            InboundBurst = ParseInt("TS_CHANNELS_INBOUND_BURST", 100, 1),
            PresenceRefresh = TimeSpan.FromSeconds(refresh),
            PresenceTtl = TimeSpan.FromSeconds(Math.Max(refresh * 3, ParseInt("TS_CHANNELS_PRESENCE_TTL_SECONDS", 30, 2))),
            ReauthorizeInterval = TimeSpan.FromSeconds(ParseInt("TS_CHANNELS_REAUTH_SECONDS", 60, 5)),
            SubjectPrefix = Environment.GetEnvironmentVariable("TS_CHANNELS_SUBJECT_PREFIX") is { Length: > 0 } prefix ? prefix.Trim() : "terrascale.channels",
        };
    }

    private static bool ParseBool(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim().ToUpperInvariant() switch
        {
            "1" or "TRUE" or "YES" or "ON" => true,
            _ => false,
        };

    private static int ParseInt(string name, int fallback, int min) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw
        && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
}
