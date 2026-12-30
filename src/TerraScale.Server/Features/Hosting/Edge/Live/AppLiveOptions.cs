using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal sealed class AppLiveFeature : IAppHostingFeature
{
    public void Register(IServiceCollection services, ServerConfig config)
    {
        services.TryAddSingleton(_ => AppLiveOptions.FromEnvironment());
        services.TryAddSingleton<AppLiveWatchHub>();
        services.TryAddSingleton(static sp => new AppLiveHub(
            sp.GetRequiredService<RealtimeAdmission>(),
            sp.GetRequiredService<AppLiveWatchHub>(),
            sp.GetRequiredService<AppRooms>(),
            sp.GetRequiredService<AppLiveOptions>())
        {
            Errors = sp.GetService<ErrorSink>(),
        });
    }
}

public sealed record AppLiveOptions
{
    public const int DefaultHeartbeatSeconds = 15;
    public const int DefaultReauthorizeSeconds = 60;
    public const int MaxReauthorizeSeconds = 60;
    public const int DefaultSlowClientFlushSeconds = 30;
    public const int DefaultTerminalFlushSeconds = 2;
    public const int DefaultMaxStreamsPerApp = 256;
    public const int DefaultMaxWatchesPerStream = 16;
    public const int DefaultMaxParallelRendersPerApp = 8;
    public const int DefaultMaxMergedChanges = 256;
    public const int DefaultClientQueueCapacity = 32;
    public const int DefaultMaxConsecutiveRenderFailures = 5;
    public const int DefaultCatchupWindowSeconds = 5;
    public const int DefaultMaxRecentCommitsPerCollection = 64;
    public const int DefaultMaxTrackedCollections = 4_096;

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(DefaultHeartbeatSeconds);
    public TimeSpan ReauthorizeInterval { get; init; } = TimeSpan.FromSeconds(DefaultReauthorizeSeconds);
    public TimeSpan SlowClientFlushTimeout { get; init; } = TimeSpan.FromSeconds(DefaultSlowClientFlushSeconds);
    public TimeSpan TerminalFlushTimeout { get; init; } = TimeSpan.FromSeconds(DefaultTerminalFlushSeconds);
    public int MaxStreamsPerApp { get; init; } = DefaultMaxStreamsPerApp;
    public int MaxWatchesPerStream { get; init; } = DefaultMaxWatchesPerStream;
    public int MaxParallelRendersPerApp { get; init; } = DefaultMaxParallelRendersPerApp;
    public int MaxMergedChanges { get; init; } = DefaultMaxMergedChanges;
    public int ClientQueueCapacity { get; init; } = DefaultClientQueueCapacity;
    public int MaxConsecutiveRenderFailures { get; init; } = DefaultMaxConsecutiveRenderFailures;
    public TimeSpan CatchupWindow { get; init; } = TimeSpan.FromSeconds(DefaultCatchupWindowSeconds);
    public int MaxRecentCommitsPerCollection { get; init; } = DefaultMaxRecentCommitsPerCollection;
    public int MaxTrackedCollections { get; init; } = DefaultMaxTrackedCollections;

    public TimeSpan EffectiveReauthorizeInterval(RealtimeConfig realtime)
    {
        var max = TimeSpan.FromSeconds(MaxReauthorizeSeconds);
        var candidate = ReauthorizeInterval;
        if (realtime.ReauthorizeInterval > TimeSpan.Zero && realtime.ReauthorizeInterval < candidate)
        {
            candidate = realtime.ReauthorizeInterval;
        }

        return candidate <= TimeSpan.Zero ? max : candidate > max ? max : candidate;
    }

    public static AppLiveOptions FromEnvironment()
    {
        var defaults = new AppLiveOptions();
        return new AppLiveOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(ParseInt("TS_APP_LIVE_HEARTBEAT_SECONDS", DefaultHeartbeatSeconds, 1, 60)),
            ReauthorizeInterval = TimeSpan.FromSeconds(ParseInt("TS_APP_LIVE_REAUTH_SECONDS", DefaultReauthorizeSeconds, 1, MaxReauthorizeSeconds)),
            SlowClientFlushTimeout = TimeSpan.FromSeconds(ParseInt("TS_APP_LIVE_SLOW_CLIENT_FLUSH_SECONDS", DefaultSlowClientFlushSeconds, 1, 300)),
            TerminalFlushTimeout = defaults.TerminalFlushTimeout,
            MaxStreamsPerApp = ParseInt("TS_APP_LIVE_MAX_PER_APP", DefaultMaxStreamsPerApp, 1, 100_000),
            MaxWatchesPerStream = ParseInt("TS_APP_LIVE_MAX_WATCHES", DefaultMaxWatchesPerStream, 1, 64),
            MaxParallelRendersPerApp = ParseInt("TS_APP_LIVE_MAX_PARALLEL_RENDERS", DefaultMaxParallelRendersPerApp, 1, 128),
            MaxMergedChanges = ParseInt("TS_APP_LIVE_MAX_MERGED_CHANGES", DefaultMaxMergedChanges, 1, 4_096),
            ClientQueueCapacity = ParseInt("TS_APP_LIVE_CLIENT_QUEUE", DefaultClientQueueCapacity, 2, 1_024),
            MaxConsecutiveRenderFailures = ParseInt("TS_APP_LIVE_MAX_FAILURES", DefaultMaxConsecutiveRenderFailures, 1, 100),
            CatchupWindow = TimeSpan.FromSeconds(ParseInt("TS_APP_LIVE_CATCHUP_WINDOW_SECONDS", DefaultCatchupWindowSeconds, 1, 60)),
            MaxRecentCommitsPerCollection = defaults.MaxRecentCommitsPerCollection,
            MaxTrackedCollections = defaults.MaxTrackedCollections,
        };
    }

    private static int ParseInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return raw is { Length: > 0 } && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;
    }
}
