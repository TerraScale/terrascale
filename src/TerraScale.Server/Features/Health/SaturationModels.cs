using TerraScale.Functions.Runner;
using TerraScale.Server.Features.Memory;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure.Mail;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Health;

public sealed record SaturationReport(
    string Region,
    string Node,
    DateTimeOffset CollectedAt,
    ProcessSaturation Process,
    DiskSaturation? Disk,
    RealtimeSaturation? Realtime,
    WebhookSaturation? Webhooks,
    AnalyticsSaturation? Analytics,
    ReplicationSaturation? Replication,
    TieringSaturation? Tiering,
    ObjectStorageSaturation ObjectStorage,
    EngineSaturation Engine,
    MailSaturation? Mail,
    StreamSaturation Streams,
    AuthGuessSaturation? AuthGuesses,
    ObjectUploadSaturation ObjectUploads)
{
    public RunnerPoolHealth? Functions { get; init; }

    public TerraScale.Functions.Capacity.FunctionCapacityReport? FunctionsCapacity { get; init; }

    public TerraScale.Server.Features.Functions.FunctionUsageReport? FunctionsUsage { get; init; }

    public TerraScale.Server.Features.Channels.ChannelsSaturation? Channels { get; init; }
}

public sealed record ProcessSaturation(
    long WorkingSetBytes,
    long GcHeapBytes,
    int ThreadPoolThreads,
    long ThreadPoolPendingWorkItems,
    double UptimeSeconds)
{
    public long? AnonymousBytes { get; init; }

    public long? MappedFileBytes { get; init; }

    public long GcCommittedBytes { get; init; }
}

public sealed record DiskSaturation(long AvailableBytes, long TotalBytes, long MinFreeBytes);

public sealed record RealtimeSaturation(
    int ActiveSubscribers,
    int Topics,
    int DispatchQueueDepth,
    int DispatchQueueCapacity,
    long DroppedBatches,
    long Rejected,
    bool Stopping);

public sealed record WebhookSaturation(
    int InFlight,
    int OpenBreakers,
    int PendingDispatches,
    long BridgeQueued,
    long BridgeDropped,
    bool OverdueHeld,
    DateTimeOffset? OverdueHeldSince,
    string? OverdueHeldFor);

public sealed record AnalyticsSaturation(
    long ActiveBuckets,
    int MaxInflightBuckets,
    long DroppedRecords,
    long Flushes,
    long BillingFailures);

public sealed record ReplicationSaturation(
    int Peers,
    int ReachablePeers,
    int ActiveDatabases,
    long DroppedOutboundBatches,
    long DroppedStaleEpochOps,
    long RestoreDiscardedWrites)
{
    public double? BehindMs { get; init; }

    public double? ApplyDelayP95Ms { get; init; }

    public IReadOnlyList<RegionReplicationLag> Regions { get; init; } = [];

    public int UnacknowledgedDatabases { get; init; }

    public long RestoredCascadeChildren { get; init; }

    public long UnrestoredCascadeChildren { get; init; }

    public long SplitCascadeChildren { get; init; }

    public int SplitCascadeDatabases { get; init; }
}

public sealed record TieringSaturation(bool Enabled, long PendingS3Tasks);

public sealed record ObjectStorageSaturation(string Status, double? LatencyMs, DateTimeOffset? CheckedAt)
{
    public LatencySnapshot? Operations { get; init; }

    public long CustomerUploadBytes { get; init; }

    public long CustomerUploadPuts { get; init; }
}

public sealed record ObjectUploadSaturation(
    long WindowBytes,
    long BudgetBytes,
    long WindowPuts,
    long BudgetPuts,
    bool Exhausted,
    long RefusedTotal);

public sealed record EngineSaturation(int OpenDatabases, long TotalDatabaseBytes, long TotalWalBytes)
{
    public DatabaseMemoryStatus? Memory { get; init; }
}

public sealed record MailSaturation(
    bool Configured,
    string Strategy,
    int PendingQueue,
    int RetryingCount,
    int InFlightCount,
    int FailedCount,
    IReadOnlyList<MailProviderHealth> Providers);

public sealed record StreamSaturation(int Realtime, int Live);

public sealed record AuthGuessSaturation(int Tracked, int Capacity);
