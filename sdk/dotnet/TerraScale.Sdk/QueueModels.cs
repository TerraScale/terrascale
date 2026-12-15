using System.Text.Json;

namespace TerraScale.Sdk;

public sealed record QueueOptions
{
    public string Collection { get; init; } = QueueRecordFormat.DefaultCollection;

    public string Tenant { get; init; } = string.Empty;

    public TimeSpan VisibilityTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxAttempts { get; init; } = 5;

    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromMinutes(5);

    public int ScanLimit { get; init; } = 16;

    public bool KeepCompletedKeys { get; init; } = true;

    public string ConsumerId { get; init; } = $"{Environment.MachineName}-{Environment.ProcessId}";
}

public sealed record EnqueueOptions
{
    public string? IdempotencyKey { get; init; }

    public TimeSpan Delay { get; init; } = TimeSpan.Zero;

    public int? MaxAttempts { get; init; }
}

public enum QueueMessageState
{
    Ready,
    Leased,
    Done,
    Dead,
}

public sealed record QueueEnqueued(string Id, string? Key, DateTimeOffset VisibleAt);

public sealed record QueueDuplicate(string Id, string Key, QueueMessageState State, int Attempts);

public sealed record QueueEmpty(string Queue);

public sealed record QueueLease<T>(
    string Id,
    string Tenant,
    string Queue,
    string? Key,
    T Payload,
    int Attempt,
    int MaxAttempts,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset ExpiresAt,
    string LeaseId,
    DateTimeOffset Version,
    string? LastError);

public sealed record QueueLeaseLost(string Id);

public sealed record QueueAcked(string Id, bool Retained);

public sealed record QueueRetryScheduled(string Id, int Attempt, DateTimeOffset VisibleAt);

public sealed record QueueDeadLettered(string Id, string Reason, int Attempts);

public sealed record QueueDeadLetter(
    string Id,
    string? Key,
    string Reason,
    int Attempts,
    int MaxAttempts,
    string? LastError,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset? DeadAt,
    JsonElement Payload,
    DateTimeOffset Version)
{
    public string Tenant { get; init; } = string.Empty;

    public string Queue { get; init; } = string.Empty;
}

public sealed record QueueDeadLetterPage(IReadOnlyList<QueueDeadLetter> Items, string? NextCursor);

public sealed record QueueRequeued(string Id, DateTimeOffset VisibleAt);

public sealed record QueueRecordChanged(string Id);

public sealed record QueueRecordDeleted(string Id);

public sealed record QueueStoreReady(string Collection, bool Created);
