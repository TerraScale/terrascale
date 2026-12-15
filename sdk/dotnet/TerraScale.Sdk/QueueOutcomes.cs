namespace TerraScale.Sdk;

public readonly union EnsureQueueStoreOutcome(QueueStoreReady, ApiFailure) : ISdkOutcome<EnsureQueueStoreOutcome>
{
    static EnsureQueueStoreOutcome ISdkOutcome<EnsureQueueStoreOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union EnqueueOutcome(QueueEnqueued, QueueDuplicate, ApiFailure);

public readonly union LeaseOutcome<T>(QueueLease<T>, QueueEmpty, ApiFailure);

public readonly union LeaseBatchOutcome<T>(IReadOnlyList<QueueLease<T>>, ApiFailure) : ISdkOutcome<LeaseBatchOutcome<T>>
{
    static LeaseBatchOutcome<T> ISdkOutcome<LeaseBatchOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ExtendLeaseOutcome<T>(QueueLease<T>, QueueLeaseLost, ApiFailure);

public readonly union AckOutcome(QueueAcked, QueueLeaseLost, ApiFailure);

public readonly union RetryOutcome(QueueRetryScheduled, QueueDeadLettered, QueueLeaseLost, ApiFailure);

public readonly union DeadLetterOutcome(QueueDeadLettered, QueueLeaseLost, ApiFailure);

public readonly union ListDeadLettersOutcome(QueueDeadLetterPage, ApiFailure) : ISdkOutcome<ListDeadLettersOutcome>
{
    static ListDeadLettersOutcome ISdkOutcome<ListDeadLettersOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RequeueOutcome(QueueRequeued, QueueRecordChanged, ApiFailure);

public readonly union DeleteDeadLetterOutcome(QueueRecordDeleted, QueueRecordChanged, ApiFailure);
