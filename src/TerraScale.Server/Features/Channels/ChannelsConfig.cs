using System.Globalization;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelsConfig
{
    public const int FrameBytes = 64 * 1024;
    public const int DefaultMaxSendQueueBytes = 512 * 1024;
    public const long DefaultMaxQueuedBytes = 128L * 1024 * 1024;
    public const int DefaultMaxPresenceBytesPerChannel = 48 * 1024;
    public const long DefaultMaxTotalPresenceBytes = 64L * 1024 * 1024;
    public const int DefaultMaxJsonDepth = 32;

    public bool Enabled { get; init; } = true;

    public int MaxFrameBytes { get; init; } = FrameBytes;

    public int MaxJsonDepth { get; init; } = DefaultMaxJsonDepth;

    public int MaxConnections { get; init; } = 10_000;

    public int MaxConnectionsPerProject { get; init; } = 10_000;

    public int MaxConnectionsPerCaller { get; init; } = 50;

    public int MaxSubscriptionsPerConnection { get; init; } = 100;

    public int MaxChannelsPerDatabase { get; init; } = 1_000;

    public int MaxChannelsPerProject { get; init; } = 10_000;

    public int MaxChannels { get; init; } = 100_000;

    public int MaxPresencePerChannel { get; init; } = 256;

    public int MaxPresenceDataBytes { get; init; } = 4_096;

    public int MaxPresenceBytesPerChannel { get; init; } = DefaultMaxPresenceBytesPerChannel;

    public long MaxPresenceBytesPerProject { get; init; } = 32L * 1024 * 1024;

    public long MaxTotalPresenceBytes { get; init; } = DefaultMaxTotalPresenceBytes;

    public int SendQueueFrames { get; init; } = 256;

    public int MaxSendQueueBytes { get; init; } = DefaultMaxSendQueueBytes;

    public long MaxQueuedBytes { get; init; } = DefaultMaxQueuedBytes;

    public int RelayQueueMessages { get; init; } = 16_384;

    public int InboundMessagesPerSecond { get; init; } = 50;

    public int InboundBurst { get; init; } = 100;

    public int CallerInboundMessagesPerSecond { get; init; } = 250;

    public int CallerInboundBurst { get; init; } = 500;

    public int ProjectInboundMessagesPerSecond { get; init; } = 10_000;

    public int ProjectInboundBurst { get; init; } = 20_000;

    public int ProjectOutboundMessagesPerSecond { get; init; } = 500_000;

    public int ProjectOutboundBurst { get; init; } = 1_000_000;

    public int OutboundMessagesPerSecond { get; init; } = 1_000;

    public int OutboundBurst { get; init; } = 2_000;

    public int MaxConsecutiveRateLimitErrors { get; init; } = 20;

    public int MaxConsecutiveInvalidFrames { get; init; } = 20;

    public TimeSpan PresenceRefresh { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan PresenceTtl { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan IdleChannelRetention { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan FragmentTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan ReauthorizeInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan RevocationCloseTimeout { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan ShutdownDrainWindow { get; init; } = TimeSpan.FromSeconds(2);

    public string SubjectPrefix { get; init; } = "terrascale.channels";

    public static ChannelsConfig FromEnvironment()
    {
        var refresh = ParseInt("TS_CHANNELS_PRESENCE_REFRESH_SECONDS", 10, 1);
        var idleSeconds = ParseIntAllowZero("TS_CHANNELS_IDLE_SECONDS", 600);
        return new ChannelsConfig
        {
            Enabled = ParseBool("TS_CHANNELS_ENABLED", fallback: true),
            MaxConnections = ParseInt("TS_CHANNELS_MAX_CONNECTIONS", 10_000, 1),
            MaxConnectionsPerProject = ParseInt("TS_CHANNELS_MAX_PER_PROJECT", 10_000, 1),
            MaxConnectionsPerCaller = ParseInt("TS_CHANNELS_MAX_PER_CALLER", 50, 1),
            MaxSubscriptionsPerConnection = ParseInt("TS_CHANNELS_MAX_SUBSCRIPTIONS", 100, 1),
            MaxChannelsPerDatabase = ParseInt("TS_CHANNELS_MAX_PER_DATABASE", 1_000, 1),
            MaxChannelsPerProject = ParseInt("TS_CHANNELS_MAX_CHANNELS_PER_PROJECT", 10_000, 1),
            MaxChannels = ParseInt("TS_CHANNELS_MAX_CHANNELS", 100_000, 1),
            MaxPresencePerChannel = ParseInt("TS_CHANNELS_MAX_PRESENCE", 256, 1),
            MaxPresenceDataBytes = ParseInt("TS_CHANNELS_MAX_PRESENCE_DATA_BYTES", 4_096, 16),
            MaxPresenceBytesPerChannel = ParseInt("TS_CHANNELS_MAX_PRESENCE_BYTES_PER_CHANNEL", DefaultMaxPresenceBytesPerChannel, 256),
            MaxPresenceBytesPerProject = ParseLong("TS_CHANNELS_MAX_PRESENCE_BYTES_PER_PROJECT", 32L * 1024 * 1024, 4_096),
            MaxTotalPresenceBytes = ParseLong("TS_CHANNELS_MAX_TOTAL_PRESENCE_BYTES", DefaultMaxTotalPresenceBytes, 4_096),
            SendQueueFrames = ParseInt("TS_CHANNELS_SEND_QUEUE", 256, 8),
            MaxSendQueueBytes = ParseInt("TS_CHANNELS_MAX_SEND_BYTES", DefaultMaxSendQueueBytes, 4_096),
            MaxQueuedBytes = ParseLong("TS_CHANNELS_MAX_QUEUED_BYTES", DefaultMaxQueuedBytes, 65_536),
            InboundMessagesPerSecond = ParseInt("TS_CHANNELS_INBOUND_RATE", 50, 1),
            InboundBurst = ParseInt("TS_CHANNELS_INBOUND_BURST", 100, 1),
            CallerInboundMessagesPerSecond = ParseInt("TS_CHANNELS_CALLER_RATE", 250, 1),
            CallerInboundBurst = ParseInt("TS_CHANNELS_CALLER_BURST", 500, 1),
            ProjectInboundMessagesPerSecond = ParseInt("TS_CHANNELS_PROJECT_INBOUND_RATE", 10_000, 1),
            ProjectInboundBurst = ParseInt("TS_CHANNELS_PROJECT_INBOUND_BURST", 20_000, 1),
            ProjectOutboundMessagesPerSecond = ParseInt("TS_CHANNELS_PROJECT_OUTBOUND_RATE", 500_000, 1),
            ProjectOutboundBurst = ParseInt("TS_CHANNELS_PROJECT_OUTBOUND_BURST", 1_000_000, 1),
            OutboundMessagesPerSecond = ParseInt("TS_CHANNELS_OUTBOUND_RATE", 1_000, 1),
            OutboundBurst = ParseInt("TS_CHANNELS_OUTBOUND_BURST", 2_000, 1),
            MaxConsecutiveRateLimitErrors = ParseInt("TS_CHANNELS_MAX_RATE_LIMIT_ERRORS", 20, 1),
            MaxConsecutiveInvalidFrames = ParseInt("TS_CHANNELS_MAX_INVALID_FRAMES", 20, 1),
            PresenceRefresh = TimeSpan.FromSeconds(refresh),
            PresenceTtl = TimeSpan.FromSeconds(Math.Max(refresh * 3, ParseInt("TS_CHANNELS_PRESENCE_TTL_SECONDS", 30, 2))),
            IdleTimeout = idleSeconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(idleSeconds),
            FragmentTimeout = TimeSpan.FromSeconds(ParseInt("TS_CHANNELS_FRAGMENT_TIMEOUT_SECONDS", 15, 1)),
            ReauthorizeInterval = TimeSpan.FromSeconds(ParseInt("TS_CHANNELS_REAUTH_SECONDS", 60, 5)),
            SubjectPrefix = ParseSubjectPrefix(Environment.GetEnvironmentVariable("TS_CHANNELS_SUBJECT_PREFIX")),
        };
    }

    private static string ParseSubjectPrefix(string? raw)
    {
        if (raw is not { Length: > 0 })
        {
            return "terrascale.channels";
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > 64 || trimmed[0] == '.' || trimmed[^1] == '.')
        {
            return "terrascale.channels";
        }

        var prevDot = false;
        foreach (var c in trimmed)
        {
            if (c == '.')
            {
                if (prevDot)
                {
                    return "terrascale.channels";
                }

                prevDot = true;
                continue;
            }

            prevDot = false;
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            {
                return "terrascale.channels";
            }
        }

        return trimmed;
    }

    private static bool ParseBool(string name, bool fallback) =>
        Environment.GetEnvironmentVariable(name)?.Trim().ToUpperInvariant() switch
        {
            "1" or "TRUE" or "YES" or "ON" => true,
            "0" or "FALSE" or "NO" or "OFF" => false,
            _ => fallback,
        };

    private static int ParseInt(string name, int fallback, int min) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw
        && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;

    private static int ParseIntAllowZero(string name, int fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw
        && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(0, parsed)
            : fallback;

    private static long ParseLong(string name, long fallback, long min) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw
        && long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
}
