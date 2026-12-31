namespace TerraScale.Engine.Replication;

public static class DeadLetterReasons
{
    public const string Invalid = "invalid";
    public const string DatabaseNewerOps = "db_newer_ops";
}

public sealed record GivenUpChange(
    string LetterId,
    string DatabaseKey,
    string Kind,
    string Collection,
    string ReasonCode,
    string Reason,
    string OriginNode,
    string MadeAt,
    string GivenUpAt,
    int Attempts);

public readonly union ListGivenUpChangesOutcome(IReadOnlyList<GivenUpChange>, StorageFailure);

public sealed record ReplicationBacklog(
    int Parked,
    int DeadLetters,
    int DatabasesWithBacklog,
    int PendingDatabaseDeletes,
    int StoppedStreams,
    string? RetryFailure,
    string? PendingDeleteFailure)
{
    public static ReplicationBacklog Empty { get; } = new(0, 0, 0, 0, 0, null, null);
}

public readonly union ReplicationBacklogOutcome(ReplicationBacklog, StorageFailure);

public sealed record ParkedOpsDrained(int Applied, int Holds, bool Complete);

public readonly union DrainParkedOutcome(ParkedOpsDrained, StorageFailure);

public sealed record StaleIncarnationSupersedes(string DatabaseKey, string Collection, int Count);

public enum ReplicationStreamDirection
{
    Pull,
    Push,
}

internal sealed record PendingDatabaseDeleteInfo(
    string DatabaseKey,
    string OpId,
    long Hlc,
    string OriginNode,
    int Attempts,
    string FirstAttemptAt,
    bool Seeded,
    bool Due,
    string Reason,
    bool MadeHere);

public sealed record PendingDatabaseDeletesRetried(
    int Attempted,
    int Deleted,
    int Resolved,
    int StillPending,
    int DeadLettered);

public readonly union RetryPendingDatabaseDeletesOutcome(PendingDatabaseDeletesRetried, StorageFailure);
