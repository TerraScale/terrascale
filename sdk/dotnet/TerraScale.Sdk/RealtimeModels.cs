using System.Text.Json;

namespace TerraScale.Sdk;

public static class ChangeEventTypes
{
    public const string Insert = "insert";

    public const string Update = "update";

    public const string Delete = "delete";

    public const string Overflow = "overflow";
}

public sealed record SubscribeOptions
{
    public string? LastEventId { get; init; }

    public long? AfterSeq { get; init; }

    public bool Reconnect { get; init; } = true;

    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    public int MaxReconnectAttempts { get; init; } = 10;
}

public sealed record CollectionChangeEvent(
    string EventId,
    long Seq,
    long Hlc,
    string OpId,
    string OriginNode,
    string EventType,
    string Database,
    string Collection,
    string DocumentId,
    JsonElement? Document,
    DateTimeOffset Timestamp,
    string? OverflowReason = null)
{
    public bool IsOverflow => string.Equals(EventType, ChangeEventTypes.Overflow, StringComparison.Ordinal);
}

public sealed record CollectionChangeEvent<T>(CollectionChangeEvent Raw, T? Document)
{
    public string EventType => Raw.EventType;

    public string DocumentId => Raw.DocumentId;

    public long Seq => Raw.Seq;

    public bool IsOverflow => Raw.IsOverflow;

    public string? OverflowReason => Raw.OverflowReason;
}

public readonly record struct SubscriptionClosed(string Reason, string? LastEventId);

public readonly union SubscriptionEnd(SubscriptionClosed, ApiFailure);

internal sealed record ChangeEventWire(
    long Seq = 0,
    long Hlc = 0,
    string? OpId = null,
    string? OriginNode = null,
    string? EventType = null,
    string? Database = null,
    string? Collection = null,
    string? DocumentId = null,
    JsonElement? Document = null,
    DateTimeOffset? Timestamp = null,
    string? Reason = null,
    string? LastEventId = null);

internal readonly record struct ServerSentEvent(string? Id, string EventType, string Data, int? RetryMilliseconds);
