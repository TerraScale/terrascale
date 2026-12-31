using System.Buffers;
using System.Text.Json;

namespace TerraScale.Engine;

public static class QueueNames
{
    public const int MaxLength = 96;
    private static readonly SearchValues<char> NameChars = SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_:-");

    public static bool IsValid(string? name) =>
        name is { Length: > 0 and <= MaxLength } && !name.AsSpan().ContainsAnyExcept(NameChars);
}

public sealed record ListQueues(int Limit = 100, string? Cursor = null);
public sealed record GetQueueCommand(string Queue, bool DeadReasons = false);
public sealed record ConfigureQueueCommand(string Queue, int? MaxAttempts = null, int? VisibilitySeconds = null, QueueOptionsChange? Options = null);
public sealed record DeleteQueueCommand(string Queue, bool Force = false, int Limit = 250);
public sealed record SendQueueCommand(string Queue, IReadOnlyList<QueueSend> Messages)
{
    public const int MaxCommitMessages = 1000;
}
public sealed record ReceiveQueueCommand(string Queue, int Limit = 1, int? VisibilitySeconds = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? Tenant { get; init; }
    public bool WaitOnly { get; init; }
    public bool RawBodyOnly { get; init; }
}
public sealed record SettleQueueCommand(string Queue, string Id, string Lease, string Action, int? DelayMs = null, int? VisibilitySeconds = null, string? Error = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? Tenant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? Reason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool KeepAttempt { get; init; }
}
public sealed record BrowseQueueMessagesCommand(string Queue, string State = "ready", int Limit = 50, string? Cursor = null);
public sealed record GetQueueMessageCommand(string Queue, string Id);
public sealed record ReplayQueueCommand(string Queue, string? Id = null, IReadOnlyList<string>? Ids = null, bool All = false, int Limit = 250, long? MaxSeq = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool DeleteSelected { get; init; }
}
public sealed record PurgeQueueCommand(string Queue, string State, int Limit = int.MaxValue, long? MaxSeq = null)
{
    public const int MaxMessages = 100_000;
    public const int MaxOlderThanSeconds = 366 * 86_400;

    public int OlderThanSeconds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? RemovedTenant { get; init; }
}
public readonly union QueueCommand(
    ListQueues,
    GetQueueCommand,
    ConfigureQueueCommand,
    DeleteQueueCommand,
    SendQueueCommand,
    ReceiveQueueCommand,
    SettleQueueCommand,
    BrowseQueueMessagesCommand,
    GetQueueMessageCommand,
    ReplayQueueCommand,
    PurgeQueueCommand,
    PublishTopicCommand,
    SubscribeQueueCommand,
    ListTopicsCommand,
    CancelQueueMessageCommand,
    ReleaseQueueMessagesCommand);

public sealed record QueueSend(JsonElement Body, int? DelayMs = null, DateTimeOffset? DeliverAt = null,
    string? DeduplicationId = null, string? Group = null,
    [property: System.Text.Json.Serialization.JsonIgnore] ReadOnlyMemory<byte> RawBodyUtf8 = default)
{
    public const int MaxPriority = 9;
    public int? Priority { get; init; }
    public long? ExpiresInMs { get; init; }
    public string? OnDuplicate { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Replaces => OnDuplicate == "replace";
    [System.Text.Json.Serialization.JsonIgnore] public bool HasExtras => Priority is > 0 || ExpiresInMs is not null || OnDuplicate is not null;
    [System.Text.Json.Serialization.JsonIgnore] public string? Tenant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int? AttemptLimit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool KeepKey { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? Traceparent { get; init; }
    public bool HasBody => !RawBodyUtf8.IsEmpty || Body.ValueKind != JsonValueKind.Undefined;

    public ReadOnlySpan<byte> BodyUtf8Span() =>
        !RawBodyUtf8.IsEmpty ? RawBodyUtf8.Span : System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(Body);
}

public sealed record QueueStats(
    string Name,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long ExpiredLeases,
    DateTimeOffset? OldestReadyAt,
    DateTimeOffset? OldestExpiredLeaseAt,
    DateTimeOffset? LastReceivedAt,
    int MaxAttempts,
    int VisibilitySeconds,
    long Enqueued,
    long Acknowledged)
{
    public bool Paused { get; init; }
    public int DeduplicationSeconds { get; init; } = QueueOptions.DefaultDeduplicationSeconds;
    public bool ContentDeduplication { get; init; }
    public bool DropExpired { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyDictionary<string, long>? DeadReasons { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public int? MaxInFlight { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public QueueRateLimit? RateLimit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<QueueSubscription>? Topics { get; init; }
}

public sealed record QueueReceipt(string Id, bool Duplicate)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Replaced { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? VisibleAt { get; init; }
}
public sealed record QueueDelivery(string Id, JsonElement Body, string? Group, int Attempt, DateTimeOffset EnqueuedAt,
    string Lease, DateTimeOffset ExpiresAt,
    [property: System.Text.Json.Serialization.JsonIgnore] byte[]? RawBodyUtf8 = null,
    [property: System.Text.Json.Serialization.JsonIgnore] long ReadyAtMs = 0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Tenant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int MaxAttempts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? Traceparent { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? LastError { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? Key { get; init; }
}
public sealed record QueueMessageInfo(
    string Id,
    JsonElement Body,
    string State,
    string? Group,
    int Attempt,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset? DueAt,
    DateTimeOffset? ExpiresAt,
    string? LastError,
    string? DeadReason)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Tenant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int MaxAttempts { get; init; }
}
public sealed record QueueList(IReadOnlyList<QueueStats> Queues, string? NextCursor = null);
public sealed record QueueSent(IReadOnlyList<QueueReceipt> Messages);
public sealed record QueueReceived(IReadOnlyList<QueueDelivery> Messages, [property: System.Text.Json.Serialization.JsonIgnore] DateTimeOffset? NextDueAt = null, [property: System.Text.Json.Serialization.JsonIgnore] int DeadLettered = 0, [property: System.Text.Json.Serialization.JsonIgnore] int LeasesExpired = 0, [property: System.Text.Json.Serialization.JsonIgnore] bool MoreReady = false);
public sealed record ReceiveQueueBatchItem(int Limit, int? VisibilitySeconds, bool RawBodyOnly);
public sealed record ReceiveQueueBatchOutcome(QueueReceived[] Results, [property: System.Text.Json.Serialization.JsonIgnore] DateTimeOffset? NextDueAt = null, [property: System.Text.Json.Serialization.JsonIgnore] int DeadLettered = 0, [property: System.Text.Json.Serialization.JsonIgnore] int LeasesExpired = 0, [property: System.Text.Json.Serialization.JsonIgnore] bool MoreReady = false);
public readonly union QueueReceiveBatchResult(ReceiveQueueBatchOutcome, QueueFailure, StorageFailure);
public sealed record AckQueueBatchItem(string Id, string Lease);
public sealed record AckQueueBatchOutcome(QueueOutcome[] Results, int AckedCount);
public readonly union QueueAckBatchResult(AckQueueBatchOutcome, QueueFailure, StorageFailure);
public sealed record QueueExchanged(AckQueueBatchOutcome Acked, QueueReceived Received);
public readonly union QueueExchangeResult(QueueExchanged, QueueFailure, StorageFailure);
public sealed record QueueStatsSample(QueueStats Stats, long NextTransitionAtMs);
public readonly union QueueStatsSampleOutcome(QueueStatsSample, QueueFailure, StorageFailure);
public sealed record QueueNamesPage(IReadOnlyList<string> Names, string? NextCursor);
public readonly union QueueNamesPageOutcome(QueueNamesPage, QueueFailure, StorageFailure);
public sealed record QueueMessagesPage(IReadOnlyList<QueueMessageInfo> Messages, string? NextCursor = null);
public sealed record QueueMutation(string Id, DateTimeOffset? ExpiresAt = null, [property: System.Text.Json.Serialization.JsonIgnore] bool DeadLettered = false)
{
    [System.Text.Json.Serialization.JsonIgnore] public int Attempt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? DueAt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? DeadReason { get; init; }
}
public sealed record QueueReplayed(
    long Replayed,
    IReadOnlyList<string> NotFound,
    [property: System.Text.Json.Serialization.JsonIgnore] bool Done = true,
    [property: System.Text.Json.Serialization.JsonIgnore] long MaxSeq = 0);
public sealed record QueuePurged(
    long Purged,
    [property: System.Text.Json.Serialization.JsonIgnore] bool Done = true,
    [property: System.Text.Json.Serialization.JsonIgnore] long MaxSeq = 0);
public sealed record QueueDeleted(
    string Name,
    long DeletedMessages,
    [property: System.Text.Json.Serialization.JsonIgnore] bool Done = true);
public sealed record QueueFailure(int Status, string Code, string Message);
public readonly union QueueOutcome(
    QueueList,
    QueueStats,
    QueueSent,
    QueueReceived,
    QueueMessageInfo,
    QueueMessagesPage,
    QueueMutation,
    QueueReplayed,
    QueuePurged,
    QueueDeleted,
    TopicPublished,
    QueueTopics,
    QueueReleased,
    QueueFailure,
    StorageFailure);
