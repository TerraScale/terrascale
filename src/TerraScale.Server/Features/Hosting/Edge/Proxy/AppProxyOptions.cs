using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

public sealed record AppProxyOptions
{
    public static AppProxyOptions Default { get; } = new();

    public int MaxConcurrentPerApp { get; init; } = 256;

    public int MaxConcurrentPerUser { get; init; } = 16;

    public TimeSpan DefaultHeaderTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan DefaultIdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan MinIdleTimeout { get; init; } = TimeSpan.FromMilliseconds(50);

    public TimeSpan MaxIdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan MaxTotalDuration { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan AccessCheckInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ClientWriteTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxRequestBodyBytes { get; init; } = AppPlatformLimits.MaxRequestBytes;

    public long MaxResponseBytes { get; init; } = AppPlatformLimits.MaxResponseBytes;

    public int MaxEventBytes { get; init; } = 256 * 1024;

    public int MaxLineBytes { get; init; } = 256 * 1024;

    public int MaxEventNameBytes { get; init; } = 128;

    public int MaxTransformOutputEvents { get; init; } = 64;

    public int ReadBufferBytes { get; init; } = 16 * 1024;
}
