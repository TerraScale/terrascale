using System.Text.Json;

namespace TerraScale.Sdk;

public static class ChangeEventTypes
{
    public const string Insert = "insert";

    public const string Update = "update";

    public const string Delete = "delete";

    public const string Overflow = "overflow";

    public const string Shutdown = "shutdown";

    public const string Revoked = "revoked";

    public const string Closed = "closed";
}

public sealed record SubscribeOptions
{
    public string? LastEventId { get; init; }

    public long? AfterSeq { get; init; }

    public bool Reconnect { get; init; } = true;

    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    public int MaxReconnectAttempts { get; init; } = int.MaxValue;

    public bool ResyncOnOverflow { get; init; } = true;

    public TimeSpan IdleTimeout { get; init; } = DefaultIdleTimeout;

    public IReadOnlyList<string>? Events { get; init; }

    public string? DocumentId { get; init; }

    public const int DefaultMaxEventBytes = 8 * 1024 * 1024;

    public const int MinimumMaxEventBytes = 65_536;

    public int MaxEventBytes { get; init; } = DefaultMaxEventBytes;

    public static TimeSpan DefaultIdleTimeout { get; } = TimeSpan.FromSeconds(60);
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
    public string? DocumentOmitted { get; init; }

    public bool IsOverflow => string.Equals(EventType, ChangeEventTypes.Overflow, StringComparison.Ordinal);
}

public sealed record CollectionChangeEvent<T>(CollectionChangeEvent Raw, T? Document)
{
    public string? DeserializationError { get; init; }

    public string EventType => Raw.EventType;

    public string DocumentId => Raw.DocumentId;

    public long Seq => Raw.Seq;

    public bool IsOverflow => Raw.IsOverflow;

    public string? OverflowReason => Raw.OverflowReason;

    public string? DocumentOmitted => Raw.DocumentOmitted;
}

public sealed record ChangeResync(string Reason, string? PreviousEventId);

public readonly union ChangeStreamEvent(CollectionChangeEvent, ChangeResync);

public readonly union ChangeStreamEvent<T>(CollectionChangeEvent<T>, ChangeResync);

public readonly record struct SubscriptionClosed(string Reason, string? LastEventId);

public static class SubscriptionCloseReasons
{
    public const string Cancelled = "cancelled";

    public const string Disposed = "disposed";

    public const string StreamEnded = "stream_ended";

    public const string Overflow = ChangeEventTypes.Overflow;

    public const string CredentialsRevoked = "credentials_revoked";
}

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
    string? LastEventId = null,
    string? DocumentOmitted = null);

internal readonly record struct ServerSentEvent(string? Id, string EventType, ReadOnlyMemory<byte> DataUtf8, int? RetryMilliseconds);
