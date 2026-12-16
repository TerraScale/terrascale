using System.Text.Json;

namespace TerraScale.Engine;

public sealed record ListQueues;
public sealed record ConfigureQueueCommand(string Queue, int? MaxAttempts = null, int? VisibilitySeconds = null);
public sealed record SendQueueCommand(string Queue, IReadOnlyList<QueueSend> Messages)
{
    public const int MaxCommitMessages = 1000;
}
public sealed record ReceiveQueueCommand(string Queue, int Limit = 1, int? VisibilitySeconds = null)
{
    public bool WaitOnly { get; init; }
    public bool RawBodyOnly { get; init; }
}
public sealed record SettleQueueCommand(string Queue, string Id, string Lease, string Action, int? DelayMs = null, int? VisibilitySeconds = null);
public sealed record DeadQueueCommand(string Queue);
public sealed record ReplayQueueCommand(string Queue, string Id);
public readonly union QueueCommand(ListQueues, ConfigureQueueCommand, SendQueueCommand, ReceiveQueueCommand, SettleQueueCommand, DeadQueueCommand, ReplayQueueCommand);

public sealed record QueueSend(JsonElement Body, int? DelayMs = null, DateTimeOffset? DeliverAt = null,
    string? DeduplicationId = null, string? Group = null,
    [property: System.Text.Json.Serialization.JsonIgnore] ReadOnlyMemory<byte> RawBodyUtf8 = default)
{
    public bool HasBody => !RawBodyUtf8.IsEmpty || Body.ValueKind != JsonValueKind.Undefined;

    public ReadOnlySpan<byte> BodyUtf8Span() =>
        !RawBodyUtf8.IsEmpty ? RawBodyUtf8.Span : System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(Body);
}
public sealed record QueueStats(string Name, long Ready, long Delayed, long InFlight, long Dead, DateTimeOffset? OldestAt,
    int MaxAttempts, int VisibilitySeconds, long Enqueued, long Acknowledged);
public sealed record QueueReceipt(string Id, bool Duplicate);
public sealed record QueueDelivery(string Id, JsonElement Body, string? Group, int Attempt, DateTimeOffset EnqueuedAt,
    string Lease, DateTimeOffset ExpiresAt,
    [property: System.Text.Json.Serialization.JsonIgnore] byte[]? RawBodyUtf8 = null);
public sealed record QueueDeadMessage(string Id, JsonElement Body, string? Group, int Attempt, DateTimeOffset EnqueuedAt);
public sealed record QueueList(IReadOnlyList<QueueStats> Queues);
public sealed record QueueSent(IReadOnlyList<QueueReceipt> Messages, [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<QueueOutboxItem>? OutboxHints = null);
public sealed record QueueReceived(IReadOnlyList<QueueDelivery> Messages, [property: System.Text.Json.Serialization.JsonIgnore] DateTimeOffset? NextDueAt = null);
public sealed record QueueDead(IReadOnlyList<QueueDeadMessage> Messages);
public sealed record QueueMutation(string Id, DateTimeOffset? ExpiresAt = null);
public sealed record QueueFailure(int Status, string Code, string Message);
public readonly union QueueOutcome(QueueList, QueueStats, QueueSent, QueueReceived, QueueDead, QueueMutation, QueueFailure, StorageFailure);
