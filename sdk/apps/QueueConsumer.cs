using System.Text.Json;

namespace TerraScale.Apps;

public sealed record QueueConsumerOptions
{
    public string Collection { get; init; } = Queues.DefaultCollection;

    public string Tenant { get; init; } = "";

    public TimeSpan VisibilityTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromMinutes(5);

    public int ScanLimit { get; init; } = 16;

    public bool KeepCompletedKeys { get; init; } = true;

    public string? ConsumerId { get; init; }

    public string? Cursor { get; init; }
}

public sealed record QueueLeaseRef(string Collection, string Tenant, string Queue, string Id, string LeaseId);

public sealed class QueueLease
{
    internal QueueLease(string collection, QueueRecord record, int attempt, long expiresAtMs, string leaseId)
    {
        Collection = collection;
        Id = record.Id;
        Tenant = record.Tenant;
        Queue = record.Queue;
        Key = record.Key;
        Payload = record.Payload;
        Attempt = attempt;
        MaxAttempts = record.MaxAttempts;
        EnqueuedAtMs = record.EnqueuedAtMs;
        ExpiresAtMs = expiresAtMs;
        LeaseId = leaseId;
        LastError = record.LastError;
    }

    public string Collection { get; }
    public string Id { get; }
    public string Tenant { get; }
    public string Queue { get; }
    public string? Key { get; }
    public JsonElement Payload { get; }
    public int Attempt { get; }
    public int MaxAttempts { get; }
    public long EnqueuedAtMs { get; }
    public long ExpiresAtMs { get; }
    public string LeaseId { get; }
    public string? LastError { get; }

    public QueueLeaseRef Ref => new(Collection, Tenant, Queue, Id, LeaseId);
}

public sealed class QueueRead
{
    private readonly Func<Response> _create;

    internal QueueRead(Func<Response> create) => _create = create;

    public Response ToResponse() => _create();
}

public abstract class QueueChange
{
    private protected QueueChange(IReadOnlyList<QueueWrite> writes) => Writes = writes;

    internal IReadOnlyList<QueueWrite> Writes { get; }
}

public sealed record QueueExhausted(string Id, int Attempts);

public sealed record QueueEmpty(string Queue)
{
    public string? NextCursor { get; init; }
}

public sealed record QueueLeaseLost(string Id);

public sealed class QueueLeased : QueueChange
{
    internal QueueLeased(IReadOnlyList<QueueLease> leases, IReadOnlyList<QueueExhausted> deadLettered, IReadOnlyList<QueueWrite> writes, string? nextCursor = null)
        : base(writes)
    {
        Leases = leases;
        DeadLettered = deadLettered;
        NextCursor = nextCursor;
    }

    public IReadOnlyList<QueueLease> Leases { get; }
    public IReadOnlyList<QueueExhausted> DeadLettered { get; }
    public string? NextCursor { get; }
}

public sealed class QueueAcked : QueueChange
{
    internal QueueAcked(string id, bool retained, QueueWrite write) : base([write])
    {
        Id = id;
        Retained = retained;
    }

    public string Id { get; }
    public bool Retained { get; }
}

public sealed class QueueRetryScheduled : QueueChange
{
    internal QueueRetryScheduled(string id, int attempt, long visibleAtMs, QueueWrite write) : base([write])
    {
        Id = id;
        Attempt = attempt;
        VisibleAtMs = visibleAtMs;
    }

    public string Id { get; }
    public int Attempt { get; }
    public long VisibleAtMs { get; }
}

public sealed class QueueDeadLettered : QueueChange
{
    internal QueueDeadLettered(string id, string reason, int attempts, QueueWrite write) : base([write])
    {
        Id = id;
        Reason = reason;
        Attempts = attempts;
    }

    public string Id { get; }
    public string Reason { get; }
    public int Attempts { get; }
}

public sealed class QueueLeaseExtended : QueueChange
{
    internal QueueLeaseExtended(QueueLeaseRef lease, long expiresAtMs, QueueWrite write) : base([write])
    {
        Lease = lease;
        ExpiresAtMs = expiresAtMs;
    }

    public QueueLeaseRef Lease { get; }
    public long ExpiresAtMs { get; }
}

public readonly union QueueLeaseResult(QueueRead, QueueLeased, QueueEmpty, QueueRejected);

public readonly union QueueAckResult(QueueRead, QueueAcked, QueueLeaseLost, QueueRejected);

public readonly union QueueRetryResult(QueueRead, QueueRetryScheduled, QueueDeadLettered, QueueLeaseLost, QueueRejected);

public readonly union QueueDeadLetterResult(QueueRead, QueueDeadLettered, QueueLeaseLost, QueueRejected);

public readonly union QueueExtendResult(QueueRead, QueueLeaseExtended, QueueLeaseLost, QueueRejected);
