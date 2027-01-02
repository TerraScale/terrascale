namespace TerraScale.Engine.Replication;

public sealed record OpLogPeerHold(string PeerNode, long Seq);

public sealed record OpLogCompactionPlan(
    long RestoreEpoch,
    IReadOnlyList<OpLogPeerHold> PeerHolds,
    DateTimeOffset RetentionCutoff,
    DateTimeOffset DeletedCutoff,
    long ScannedThrough,
    int BatchSize,
    int MaxBatches,
    TimeSpan BatchPause)
{
    public long SettledHorizon { get; init; }

    public bool CompactLiveWrites { get; init; } = true;

    public bool Standalone { get; init; }
}

public readonly record struct OpLogConsumerHold(string Consumer, long Seq, DateTimeOffset UpdatedAt);

public readonly record struct OpLogHeldByPeer(string PeerNode, long Seq);

public readonly record struct OpLogHeldByConsumer(OpLogConsumerHold Consumer);

public readonly record struct OpLogHeldByRetention(DateTimeOffset Cutoff);

public readonly record struct OpLogNotHeld;

public readonly union OpLogHolder(OpLogHeldByPeer, OpLogHeldByConsumer, OpLogHeldByRetention, OpLogNotHeld);

public sealed record OpLogCompactionPass(
    string DatabaseKey,
    long RestoreEpoch,
    long LastSeq,
    long Rows,
    long Horizon,
    OpLogHolder HeldBy,
    long Removed,
    long CompactedThrough,
    long ScannedThrough,
    DateTimeOffset? OldestRetainedAt,
    DateTimeOffset? LastWriteAt,
    bool MoreWork,
    int Batches,
    TimeSpan LongestGateHold)
{
    public DateTimeOffset? DeleteEffectsExpireAt { get; init; }

    public bool TailWaits { get; init; }
}

public readonly record struct OpLogCompactionCold(string DatabaseKey);

public readonly record struct OpLogEpochMoved(string DatabaseKey, long RestoreEpoch);

public readonly union OpLogCompactionOutcome(OpLogCompactionPass, OpLogCompactionCold, OpLogEpochMoved, StorageFailure);

public sealed record ChangeFeedPage(IReadOnlyList<OpLogEntry> Entries, long CompactedThrough, long LastSeq);

public readonly union ChangeFeedOutcome(ChangeFeedPage, StorageFailure);
