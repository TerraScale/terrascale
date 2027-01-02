using System.Globalization;

namespace TerraScale.Server.Features.Replication;

public sealed record OpLogCompactionConfig(
    bool Enabled,
    TimeSpan Retention,
    TimeSpan PeerHoldBound,
    TimeSpan Interval,
    int BatchSize,
    int MaxBatches,
    TimeSpan BatchPause,
    TimeSpan FullRescanEvery)
{
    public const string EnabledVariable = "TS_OPLOG_COMPACTION";

    public const string RetentionVariable = "TS_OPLOG_RETENTION_SECONDS";

    public const string PeerHoldBoundVariable = "TS_OPLOG_PEER_HOLD_BOUND_SECONDS";

    public const string IntervalVariable = "TS_OPLOG_COMPACTION_INTERVAL_SECONDS";

    public const string BatchSizeVariable = "TS_OPLOG_COMPACTION_BATCH_SIZE";

    public const string BatchPauseVariable = "TS_OPLOG_COMPACTION_BATCH_PAUSE_MS";

    public const long DefaultRetentionSeconds = 6 * 3600;

    public const long DefaultPeerHoldBoundSeconds = 24 * 3600;

    public const long DefaultIntervalSeconds = 60;

    public const int DefaultBatchSize = 500;

    public const int DefaultMaxBatches = 200;

    public const long DefaultBatchPauseMs = 25;

    public TimeSpan DeletedRetention => Retention > PeerHoldBound ? Retention : PeerHoldBound;

    public static OpLogCompactionConfig Load()
    {
        var retention = TimeSpan.FromSeconds(ReadLong(RetentionVariable, DefaultRetentionSeconds, 0));
        var peerHoldBound = TimeSpan.FromSeconds(ReadLong(PeerHoldBoundVariable, DefaultPeerHoldBoundSeconds, 1));
        var rescan = retention > TimeSpan.FromHours(1) ? retention : TimeSpan.FromHours(1);
        return new OpLogCompactionConfig(
            !string.Equals(Environment.GetEnvironmentVariable(EnabledVariable), "off", StringComparison.OrdinalIgnoreCase),
            retention,
            peerHoldBound,
            TimeSpan.FromSeconds(ReadLong(IntervalVariable, DefaultIntervalSeconds, 1)),
            (int)Math.Clamp(ReadLong(BatchSizeVariable, DefaultBatchSize, 1), 1, 10_000),
            DefaultMaxBatches,
            TimeSpan.FromMilliseconds(ReadLong(BatchPauseVariable, DefaultBatchPauseMs, 0)),
            rescan < peerHoldBound ? rescan : peerHoldBound);
    }

    private static long ReadLong(string name, long fallback, long min) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= min
            ? parsed
            : fallback;
}
