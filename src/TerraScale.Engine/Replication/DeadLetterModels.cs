namespace TerraScale.Engine.Replication;

public static class DeadLetterReasons
{
    public const string Invalid = "invalid";
    public const string ParkCapacity = "park_capacity";
    public const string ParkExpired = "park_expired";
    public const string DatabaseNewerOps = "db_newer_ops";
}

public sealed record DeadLetterInfo(
    string LetterId,
    OpLogEntry Op,
    string SourcePeer,
    string ReasonCode,
    string Reason,
    int Attempts,
    string FirstAttemptAt,
    string LastAttemptAt);

public readonly union ListDeadLettersOutcome(IReadOnlyList<DeadLetterInfo>, StorageFailure);

public sealed record DeadLettersRedriven(
    string DatabaseKey,
    int Attempted,
    int Applied,
    int Resolved,
    int Parked,
    int Remaining);

public readonly record struct DeadLetterNotFound(string DatabaseKey, string LetterId);

public readonly union RedriveDeadLettersOutcome(DeadLettersRedriven, DeadLetterNotFound, StorageFailure);

public sealed record DeadLetterReasonCount(string ReasonCode, int Count, string OldestAt);

public sealed record ReplicationBacklog(
    int Parked,
    string? OldestParkedAt,
    int DeadLettered,
    IReadOnlyList<DeadLetterReasonCount> DeadLettersByReason,
    int PendingDatabaseDeletes,
    string? OldestPendingDatabaseDeleteAt)
{
    public static ReplicationBacklog Empty { get; } = new(0, null, 0, [], 0, null);
}

public readonly union ReplicationBacklogOutcome(ReplicationBacklog, StorageFailure);

public sealed record PendingDatabaseDeleteInfo(
    string DatabaseKey,
    string OpId,
    long Hlc,
    string OriginNode,
    string Reason,
    int Attempts,
    string FirstAttemptAt,
    string LastAttemptAt,
    string NextAttemptAt);

public readonly union ListPendingDatabaseDeletesOutcome(IReadOnlyList<PendingDatabaseDeleteInfo>, StorageFailure);

public sealed record PendingDatabaseDeletesRetried(
    int Attempted,
    int Deleted,
    int Resolved,
    int StillPending,
    int DeadLettered);

public readonly union RetryPendingDatabaseDeletesOutcome(PendingDatabaseDeletesRetried, StorageFailure);
