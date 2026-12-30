namespace TerraScale.Server.Features.Channels;

public readonly record struct ChannelPlanLimits(
    string PlanSlug,
    int MaxConnections,
    int MaxChannels,
    int MaxInboundPerSecond,
    int MaxOutboundPerSecond,
    int MaxPresencePerChannel,
    long MaxPresenceBytes)
{
    public static ChannelPlanLimits ForPlan(string? slug, ChannelsConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var (connections, channels, inbound, outbound, presence, presenceBytes) = slug switch
        {
            "free" => (50, 100, 50, 500, 64, 2L * 1024 * 1024),
            "hobby" => (250, 500, 150, 1_500, 128, 8L * 1024 * 1024),
            "pro" => (1_000, 2_000, 400, 4_000, 256, 16L * 1024 * 1024),
            "scale" => (5_000, 5_000, 1_000, 10_000, 256, 24L * 1024 * 1024),
            "enterprise" or "platform" => (config.MaxConnectionsPerProject, config.MaxChannelsPerProject, config.ProjectInboundMessagesPerSecond, config.ProjectOutboundMessagesPerSecond, config.MaxPresencePerChannel, config.MaxPresenceBytesPerProject),
            _ => (50, 100, 50, 500, 64, 2L * 1024 * 1024),
        };
        var maxIn = Math.Min(config.ProjectInboundMessagesPerSecond, config.ServerInboundMessagesPerSecond);
        var maxOut = Math.Min(config.ProjectOutboundMessagesPerSecond, config.ServerOutboundMessagesPerSecond);
        return new ChannelPlanLimits(
            slug ?? "free",
            Math.Min(Math.Min(connections, config.MaxConnectionsPerProject), config.MaxConnections),
            Math.Min(Math.Min(channels, config.MaxChannelsPerProject), config.MaxChannels),
            Math.Min(inbound, maxIn),
            Math.Min(outbound, maxOut),
            Math.Min(presence, config.MaxPresencePerChannel),
            Math.Min(presenceBytes, config.MaxPresenceBytesPerProject));
    }
}

internal sealed class ChannelRateBucket
{
    private readonly Lock _lock = new();
    private double _tokens;
    private long _lastRefill;

    public ChannelRateBucket(double initialTokens, long nowTicks)
    {
        _tokens = initialTokens;
        _lastRefill = nowTicks;
    }

    public bool TryTake(long nowTicks, double tokensPerTick, double burst, int count = 1)
    {
        lock (_lock)
        {
            var delta = nowTicks - _lastRefill;
            if (delta > 0)
            {
                _lastRefill = nowTicks;
                _tokens = Math.Min(burst, _tokens + (delta * tokensPerTick));
            }

            if (_tokens < count)
            {
                return false;
            }

            _tokens -= count;
            return true;
        }
    }
}

public static class ChannelCloseCodes
{
    public const string Closed = "closed";
    public const string IdleTimeout = "idle_timeout";
    public const string ServerShuttingDown = "server_shutting_down";
    public const string KeepAliveTimeout = "keepalive_timeout";
    public const string ProtocolError = "protocol_error";
    public const string FragmentTimeout = "fragment_timeout";
    public const string InvalidMessage = "invalid_message";
    public const string InvalidUtf8 = "invalid_utf8";
    public const string SlowConsumer = "slow_consumer";
    public const string MemoryPressure = "memory_pressure";
    public const string RateLimited = "rate_limited";
    public const string FrameTooLarge = "frame_too_large";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string InsufficientScope = "insufficient_scope";
    public const string ApiKeyRevoked = "api_key_revoked";
    public const string SessionRevoked = "session_revoked";
    public const string ProjectDeleted = "project_deleted";
    public const string DatabaseDeleted = "database_deleted";
    public const string QuotaExceeded = "quota_exceeded";
    public const string InternalError = "internal_error";

    public static bool IsImmediateAbort(string code) => code is
        SlowConsumer
        or MemoryPressure;

    public static bool IsFastClose(string code) => code is
        ApiKeyRevoked
        or SessionRevoked
        or Unauthorized
        or Forbidden
        or InsufficientScope
        or ProjectDeleted
        or DatabaseDeleted
        or QuotaExceeded
        or ServerShuttingDown
        or IdleTimeout
        or RateLimited
        or ProtocolError
        or FragmentTimeout
        or InvalidUtf8
        or FrameTooLarge;
}
