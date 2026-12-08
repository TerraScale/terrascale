using System.Globalization;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed record LiveConfig
{
    public const int DefaultQueryLimit = 50;

    public static readonly TimeSpan MaxQueryBudget = TimeSpan.FromSeconds(2);

    public bool Enabled { get; init; } = true;

    public int MaxQueriesPerStream { get; init; } = 16;

    public int MaxRowsPerQuery { get; init; } = 500;

    public int MaxIncludeDepth { get; init; } = 2;

    public int MaxIncludePerParent { get; init; } = 50;

    public int MaxAggregateRows { get; init; } = 500;

    public int MaxMaterializedRowsPerStream { get; init; } = 5000;

    public long MaxRetainedBytesPerStream { get; init; } = 4 * 1024 * 1024;

    public long MaxRetainedBytesPerDatabase { get; init; } = 64L * 1024 * 1024;

    public long MaxRetainedBytesPerProject { get; init; } = 256L * 1024 * 1024;

    public long MaxRetainedBytesPerNode { get; init; } = 1024L * 1024 * 1024;

    public int MaxSharedQueriesPerDatabase { get; init; } = 1000;

    public int MaxSharedQueriesPerNode { get; init; } = 50_000;

    public int MaxConcurrentRequeries { get; init; } = Math.Max(2, Environment.ProcessorCount);

    public TimeSpan QueryBudget { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan TickSlice { get; init; } = TimeSpan.FromMilliseconds(50);

    public TimeSpan MinTickInterval { get; init; } = TimeSpan.FromMilliseconds(1);

    public TimeSpan MaxTickInterval { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan WatermarkInterval { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan WatermarkWaitTimeout { get; init; } = TimeSpan.FromMilliseconds(5);

    public TimeSpan PromptInterval { get; init; } = TimeSpan.FromMilliseconds(25);

    public TimeSpan SlowClientFlushTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan ReauthorizeInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan UsageFlushInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ShutdownRetry { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan FirstFrameWait => TickSlice * 2;

    public TimeSpan UnitBound => TickSlice * 2;

    public LiveLimits Limits => new(MaxRowsPerQuery, MaxIncludeDepth, MaxIncludePerParent, MaxAggregateRows, QueryBudget, TickSlice);

    public static LiveConfig FromEnvironment()
    {
        var defaults = new LiveConfig();
        var minTick = Millis("TS_LIVE_MIN_TICK_MS", defaults.MinTickInterval, 1);
        var queryBudget = Min(MaxQueryBudget, Millis("TS_LIVE_QUERY_BUDGET_MS", defaults.QueryBudget, 10));
        return new LiveConfig
        {
            Enabled = Bool("TS_LIVE_ENABLED", defaults.Enabled),
            MaxQueriesPerStream = Int("TS_LIVE_MAX_QUERIES_PER_STREAM", defaults.MaxQueriesPerStream, 1),
            MaxRowsPerQuery = Int("TS_LIVE_MAX_ROWS_PER_QUERY", defaults.MaxRowsPerQuery, 1),
            MaxIncludeDepth = Int("TS_LIVE_MAX_INCLUDE_DEPTH", defaults.MaxIncludeDepth, 0),
            MaxIncludePerParent = Int("TS_LIVE_MAX_INCLUDE_PER_PARENT", defaults.MaxIncludePerParent, 1),
            MaxAggregateRows = Int("TS_LIVE_MAX_AGGREGATE_ROWS", defaults.MaxAggregateRows, 1),
            MaxMaterializedRowsPerStream = Int("TS_LIVE_MAX_MATERIALIZED_ROWS_PER_STREAM", defaults.MaxMaterializedRowsPerStream, 1),
            MaxRetainedBytesPerStream = Long("TS_LIVE_MAX_RETAINED_BYTES_PER_STREAM", defaults.MaxRetainedBytesPerStream, 1024),
            MaxRetainedBytesPerDatabase = Long("TS_LIVE_MAX_RETAINED_BYTES_PER_DATABASE", defaults.MaxRetainedBytesPerDatabase, 1024),
            MaxRetainedBytesPerProject = Long("TS_LIVE_MAX_RETAINED_BYTES_PER_PROJECT", defaults.MaxRetainedBytesPerProject, 1024),
            MaxRetainedBytesPerNode = Long("TS_LIVE_MAX_RETAINED_BYTES_PER_NODE", defaults.MaxRetainedBytesPerNode, 1024),
            MaxSharedQueriesPerDatabase = Int("TS_LIVE_MAX_SHARED_QUERIES_PER_DATABASE", defaults.MaxSharedQueriesPerDatabase, 1),
            MaxSharedQueriesPerNode = Int("TS_LIVE_MAX_SHARED_QUERIES_PER_NODE", defaults.MaxSharedQueriesPerNode, 1),
            MaxConcurrentRequeries = Int("TS_LIVE_MAX_CONCURRENT_REQUERIES", defaults.MaxConcurrentRequeries, 1),
            QueryBudget = queryBudget,
            TickSlice = Min(queryBudget, Millis("TS_LIVE_TICK_SLICE_MS", defaults.TickSlice, 1)),
            MinTickInterval = minTick,
            MaxTickInterval = Max(minTick, Millis("TS_LIVE_MAX_TICK_MS", defaults.MaxTickInterval, 1)),
            WatermarkInterval = Max(minTick, Millis("TS_LIVE_WATERMARK_INTERVAL_MS", defaults.WatermarkInterval, 1)),
            WatermarkWaitTimeout = Millis("TS_LIVE_WATERMARK_WAIT_MS", defaults.WatermarkWaitTimeout, 0),
            PromptInterval = Max(minTick, Millis("TS_LIVE_PROMPT_INTERVAL_MS", defaults.PromptInterval, 1)),
            SlowClientFlushTimeout = Seconds("TS_LIVE_SLOW_CLIENT_FLUSH_SECONDS", defaults.SlowClientFlushTimeout, 1),
            HeartbeatInterval = Seconds("TS_LIVE_HEARTBEAT_SECONDS", defaults.HeartbeatInterval, 1),
            ReauthorizeInterval = Seconds("TS_LIVE_REAUTH_SECONDS", defaults.ReauthorizeInterval, 5),
            UsageFlushInterval = Seconds("TS_LIVE_USAGE_FLUSH_SECONDS", defaults.UsageFlushInterval, 1),
            ShutdownRetry = Seconds("TS_LIVE_SHUTDOWN_RETRY_SECONDS", defaults.ShutdownRetry, 1),
        };
    }

    private static TimeSpan Max(TimeSpan floor, TimeSpan value) => value < floor ? floor : value;

    private static TimeSpan Min(TimeSpan ceiling, TimeSpan value) => value > ceiling ? ceiling : value;

    private static string Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : string.Empty;

    private static bool Bool(string name, bool fallback)
    {
        var raw = Read(name);
        if (raw.Length == 0)
        {
            return fallback;
        }

        if (raw is "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "yes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !(raw is "0" || string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "no", StringComparison.OrdinalIgnoreCase)) && fallback;
    }

    private static int Int(string name, int fallback, int min)
    {
        var raw = Read(name);
        return raw.Length > 0 && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
    }

    private static long Long(string name, long fallback, long min)
    {
        var raw = Read(name);
        return raw.Length > 0 && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
    }

    private static TimeSpan Millis(string name, TimeSpan fallback, int min) =>
        TimeSpan.FromMilliseconds(Int(name, (int)fallback.TotalMilliseconds, min));

    private static TimeSpan Seconds(string name, TimeSpan fallback, int min) =>
        TimeSpan.FromSeconds(Int(name, (int)fallback.TotalSeconds, min));
}
