using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Replication;

public sealed record PeerDescriptor(string Node, string Region, string Url);

public sealed record PeerSyncState(
    string Node,
    string Region,
    string Url,
    bool Reachable,
    DateTimeOffset? LastSuccessAt,
    string? LastError);

public sealed record ReplicationStatusResponse(
    string Node,
    string Region,
    long CurrentHlc,
    IReadOnlyList<PeerSyncState> Peers,
    IReadOnlyList<DatabaseReplicationSummary> Databases)
{
    public ReplicationCompressionSummary? Compression { get; init; }

    public ReplicationWaiterSummary? Waiters { get; init; }

    public ReplicationBacklogStatus? Backlog { get; init; }

    public ChangeIndexMark? Index { get; init; }

    public ConvergenceSummary? Convergence { get; init; }

    public long FileReconcileHeldBuckets { get; init; }

    public string? FileOpLogHold { get; init; }

    public IReadOnlyList<RestoreEpochStatus>? Restores { get; init; }

    public OpLogCompactionSummary? OpLog { get; init; }

    public ReplicationWireCapabilities? Capabilities { get; init; }

    public string? PlatformLayout { get; init; }

    public ReplicationFileHead? Files { get; init; }

    public bool Retiring { get; init; }

    public bool HandedOver { get; init; }
}

public sealed record ReplicationFileHead(string CatalogId, long HeadSeq, long HeadHlc);

public sealed record ReplicationWireCapabilities(
    bool BatchPush,
    bool BatchPull,
    bool ZstdRequests)
{
    public static ReplicationWireCapabilities Current => new(BatchPush: true, BatchPull: true, ZstdRequests: true)
    {
        KeyAccess = KeyAccessLevels.Current,
        QueueLeaseVersion = 1,
        Relay = true,
        RelayLimit = ReplicationCoordinator.MaxRelayTargets,
        BinaryDelta = true,
        PushStream = true,
    };

    public bool Relay { get; init; }

    public int RelayLimit { get; init; }

    public bool PushStream { get; init; }

    public bool BinaryDelta { get; init; }

    public int KeyAccess { get; init; }

    public int QueueLeaseVersion { get; init; }
}

public sealed record RestoreEpochStatus(string DatabaseKey, long LocalEpoch, long AuthoritativeEpoch, bool AwaitingAdoption);

public sealed record ReplicationWaiterSummary(int Pulses, int PushCursors);

public sealed record ReplicationBacklogStatus(
    int Parked,
    int DeadLetters,
    int DatabasesWithBacklog,
    int PendingDatabaseDeletes,
    int StoppedStreams,
    IReadOnlyList<StaleIncarnationSupersedes> StaleIncarnationSupersedes);

public sealed record ReplicationPullResponse(
    string Node,
    string DatabaseKey,
    long HighWaterSeq,
    long MaxHlc,
    bool HasMore,
    IReadOnlyList<OpLogEntry> Entries)
{
    public long? OriginMaxHlc { get; init; }

    public long RestoreEpoch { get; init; }

    public bool? Exists { get; init; }

    public long? SystemSeq { get; init; }

    public long CompactedThrough { get; init; }

    public long QueueCompactedThrough { get; init; }
}

public sealed record ReplicationPushRequest(
    string SourceNode,
    string DatabaseKey,
    IReadOnlyList<OpLogEntry> Entries)
{
    public string[]? RelayTargets { get; init; }

    public string? RelayedBy { get; init; }

    public IReadOnlyList<OpLogSkip>? Skipped { get; init; }

    public long RestoreEpoch { get; init; }
}

public sealed record ReplicationPushResponse(
    string Node,
    string DatabaseKey,
    int Applied,
    int Duplicates,
    int Superseded,
    int Deferred,
    long LocalHighWaterSeq,
    long MaxHlc)
{
    public bool Relayed { get; init; }
}

public sealed record ReplicationPushBatchItem(
    string DatabaseKey,
    IReadOnlyList<OpLogEntry> Entries)
{
    public IReadOnlyList<OpLogSkip>? Skipped { get; init; }

    public long RestoreEpoch { get; init; }
}

public sealed record ReplicationPushBatchRequest(
    string SourceNode,
    IReadOnlyList<ReplicationPushBatchItem> Batches)
{
    public IReadOnlyList<FileOpLogRecord>? Files { get; init; }
}

public sealed record ReplicationPushBatchItemResult(
    string DatabaseKey,
    int StatusCode,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    ReplicationPushResponse? Response = null);

public sealed record ReplicationPushBatchResponse(
    string Node,
    IReadOnlyList<ReplicationPushBatchItemResult> Results)
{
    public int FilesKept { get; init; }
}

public sealed record ReplicationPullBatchItem(
    string DatabaseKey,
    long Since,
    int Limit);

public sealed record ReplicationPullBatchRequest(
    IReadOnlyList<ReplicationPullBatchItem> Databases);

public sealed record ReplicationPullBatchItemResult(
    string DatabaseKey,
    int StatusCode,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    ReplicationPullResponse? Response = null);

public sealed record ReplicationPullBatchResponse(
    string Node,
    IReadOnlyList<ReplicationPullBatchItemResult> Results);

public sealed record PeersFileDocument(IReadOnlyList<PeerDescriptor>? Peers);

public sealed record FileOpLogPageResponse(
    IReadOnlyList<FileOpLogRecord> Items,
    string CatalogId,
    long HeadSeq,
    long HeadHlc,
    long OldestSeq,
    long? AfterSeqHlc,
    long ClockHlc,
    long LastSeq,
    bool HasMore);

public sealed record FileSnapshotPageResponse(
    IReadOnlyList<FileOpLogRecord> Items,
    string CatalogId,
    long Horizon,
    FileSnapshotPhase NextPhase,
    string NextAfterBucketId,
    string NextAfterKey);

public sealed record ReplicationError(string Code, string Message);
