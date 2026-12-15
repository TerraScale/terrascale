namespace TerraScale.Engine;

public readonly record struct QueueOutboxItem(string Id, long DispatchGen, long JobSequence);

public sealed record QueueOutboxBatch(
    bool QueueExists,
    IReadOnlyList<QueueOutboxItem> Items,
    int MaxAttempts,
    int VisibilitySeconds,
    DateTimeOffset? NextDueAt,
    bool HasReadyJobs);

public readonly union QueueOutboxOutcome(QueueOutboxBatch, QueueFailure, StorageFailure);

public readonly record struct QueueOutboxAck(string Id, long DispatchGen, ulong BrokerSeq, long JobSequence);

public sealed record QueueBrokerAcked(int Updated);

public readonly union QueueBrokerAckOutcome(QueueBrokerAcked, QueueFailure, StorageFailure);

public sealed record QueueBrokerCandidate(string Id, long DispatchGen, ulong BrokerSeq);

public enum QueueBrokerAction
{
    Claimed,
    DiscardAck,
    DeadLetterAck,
    DeferNak,
    ReleaseNak,
}

public sealed record QueueBrokerDecision(QueueBrokerAction Action, QueueDelivery? Delivery = null, long DelayMs = 0);

public sealed record QueueBrokerClaimResult(
    IReadOnlyList<QueueBrokerDecision> Decisions,
    IReadOnlyList<QueueDelivery> Deliveries,
    DateTimeOffset? NextDueAt,
    bool DeadLetteredAny,
    int EffectiveVisibilitySeconds,
    int QueueVisibilitySeconds);

public readonly union QueueBrokerClaimOutcome(QueueBrokerClaimResult, QueueFailure, StorageFailure);

public sealed record QueueBrokerSettled(
    string Id,
    DateTimeOffset? ExpiresAt,
    bool DeadLettered,
    long RetryDelayMs,
    ulong BrokerSeq,
    long DispatchGen,
    bool UnblockedLane,
    bool RequeuedOutbox);

public readonly union QueueBrokerSettleOutcome(QueueBrokerSettled, QueueFailure, StorageFailure);

public sealed record QueueBrokerRecovered(int Requeued, bool DeadLetteredAny);

public readonly union QueueBrokerRecoverOutcome(QueueBrokerRecovered, QueueFailure, StorageFailure);

public sealed record QueuePendingList(IReadOnlyList<string> DueQueues, DateTimeOffset? NextDueAt);

public readonly union QueuePendingListOutcome(QueuePendingList, StorageFailure);
