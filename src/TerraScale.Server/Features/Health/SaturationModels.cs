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
    ObjectStorageSaturation ObjectStorage);

public sealed record ProcessSaturation(
    long WorkingSetBytes,
    long GcHeapBytes,
    int ThreadPoolThreads,
    long ThreadPoolPendingWorkItems,
    double UptimeSeconds);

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
    long BridgeDropped);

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
    long DroppedOutboundBatches);

public sealed record TieringSaturation(bool Enabled, long PendingS3Tasks);

public sealed record ObjectStorageSaturation(string Status, double? LatencyMs, DateTimeOffset? CheckedAt);
