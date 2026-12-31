using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public static class QueueMessageStates
{
    public const string Ready = "ready";
    public const string Delayed = "delayed";
    public const string InFlight = "in_flight";
    public const string Dead = "dead";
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

    public int DeduplicationSeconds { get; init; } = 86_400;

    public bool ContentDeduplication { get; init; }

    public bool DropExpired { get; init; }

    public IReadOnlyDictionary<string, long>? DeadReasons { get; init; }

    public int? MaxInFlight { get; init; }

    public QueueRateLimit? RateLimit { get; init; }

    public IReadOnlyList<QueueSubscription>? Topics { get; init; }
}

public sealed record QueueRateLimit(int Messages, int Seconds = 1);

public sealed record QueueSubscription(string Topic, JsonElement? Filter = null);

public sealed record QueueListOptions(int? Limit = null, string? Cursor = null);

public sealed record QueueListResponse(IReadOnlyList<QueueStats> Queues, string? NextCursor = null);

public sealed record QueueConfiguration(int? MaxAttempts = null, int? VisibilitySeconds = null)
{
    public bool? Paused { get; init; }

    public int? DeduplicationSeconds { get; init; }

    public bool? ContentDeduplication { get; init; }

    public bool? DropExpired { get; init; }

    public int? MaxInFlight { get; init; }

    public QueueRateLimit? RateLimit { get; init; }
}

public enum QueueDuplicateAction
{
    Ignore,
    Replace,
}

public sealed record QueueSendOptions(
    TimeSpan? Delay = null,
    DateTimeOffset? DeliverAt = null,
    string? DeduplicationId = null,
    string? Group = null)
{
    public string? Tenant { get; init; }

    public QueueDuplicateAction OnDuplicate { get; init; }

    public int? Priority { get; init; }

    public TimeSpan? ExpiresIn { get; init; }
}

public sealed record QueueBatchMessage(JsonElement Body, QueueSendOptions? Options = null);

public sealed record QueueSent(string Id, bool Duplicate)
{
    public string? Replaced { get; init; }
}

public sealed record QueueBatchResponse(IReadOnlyList<QueueSent> Messages);

public sealed record QueueReceiveOptions(int Limit = 1, TimeSpan? Wait = null, TimeSpan? Visibility = null)
{
    public IReadOnlyList<QueueLeaseRef>? Ack { get; init; }
}

public sealed record QueueDelivery(
    string Id,
    JsonElement Body,
    string? Group,
    int Attempt,
    DateTimeOffset EnqueuedAt,
    string Lease,
    DateTimeOffset ExpiresAt)
{
    public string? Tenant { get; init; }

    public T? BodyAs<T>(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return Body.Deserialize(typeInfo);
    }
}

public sealed record QueueReceiveResponse(IReadOnlyList<QueueDelivery> Messages)
{
    public long? Acknowledged { get; init; }

    public IReadOnlyList<string>? Lost { get; init; }
}

public readonly record struct QueueLeaseRef(string Id, string Lease);

public sealed record QueueMutation(string Id, DateTimeOffset? ExpiresAt = null);

public sealed record QueueAckBatchResponse(long Acknowledged, IReadOnlyList<string> Lost);

public sealed record QueueReleaseResponse(long Released, IReadOnlyList<string> Lost);

public sealed record QueueBrowseOptions(string State = QueueMessageStates.Ready, int? Limit = null, string? Cursor = null);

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
    public string? Tenant { get; init; }

    public T? BodyAs<T>(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return Body.Deserialize(typeInfo);
    }
}

public sealed record QueueMessagesResponse(IReadOnlyList<QueueMessageInfo> Messages, string? NextCursor = null);

public sealed record QueueReplayResponse(long Replayed, IReadOnlyList<string> NotFound);

public sealed record QueuePurgeResponse(long Purged)
{
    public bool More { get; init; }
}

public sealed record QueueDeletedResponse(string Name, bool Deleted, long DeletedMessages);

public sealed record ChannelStats(string Name, int Subscribers, int Present, long Published);

public sealed record ChannelListResponse(IReadOnlyList<ChannelStats> Channels);

public sealed record ChannelPublished(bool Published);

public sealed record ChannelPresenceMember(string Id, JsonElement Data);

public sealed record ChannelEvent(string Channel, string Event, JsonElement Data);

internal sealed record QueueSendWire(
    JsonElement Body,
    long? DelayMs = null,
    DateTimeOffset? DeliverAt = null,
    string? DeduplicationId = null,
    string? Group = null,
    string? OnDuplicate = null,
    int? Priority = null,
    long? ExpiresInMs = null,
    string? Tenant = null);

internal sealed record QueueBatchWire(IReadOnlyList<QueueSendWire> Messages);

internal sealed record QueueReceiveWire(int? Limit = null, int? WaitMs = null, int? VisibilitySeconds = null);

internal sealed record QueueSettleWire(string Id, string Lease, long? DelayMs = null, int? VisibilitySeconds = null, string? Error = null);

internal sealed record QueueAckDataWire(string Lease);

internal sealed record QueueReplayWire(string? Id = null, IReadOnlyList<string>? Ids = null, bool? All = null);

internal sealed record QueuePurgeWire(string State, int? OlderThanSeconds = null, int? Limit = null);

internal sealed record ChannelBroadcastWire(string Event, JsonElement Data);

internal sealed record ChannelFrameWire(
    string Op,
    string Channel,
    string? Event = null,
    JsonElement? Data = null,
    string? Code = null,
    string? Message = null);

public readonly union ListQueuesOutcome(QueueListResponse, ApiFailure) : ISdkOutcome<ListQueuesOutcome>
{
    static ListQueuesOutcome ISdkOutcome<ListQueuesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetQueueOutcome(QueueStats, ApiFailure) : ISdkOutcome<GetQueueOutcome>
{
    static GetQueueOutcome ISdkOutcome<GetQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ConfigureQueueOutcome(QueueStats, ApiFailure) : ISdkOutcome<ConfigureQueueOutcome>
{
    static ConfigureQueueOutcome ISdkOutcome<ConfigureQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteQueueOutcome(QueueDeletedResponse, ApiFailure) : ISdkOutcome<DeleteQueueOutcome>
{
    static DeleteQueueOutcome ISdkOutcome<DeleteQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SendQueueMessageOutcome(QueueSent, ApiFailure) : ISdkOutcome<SendQueueMessageOutcome>
{
    static SendQueueMessageOutcome ISdkOutcome<SendQueueMessageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SendQueueBatchOutcome(QueueBatchResponse, ApiFailure) : ISdkOutcome<SendQueueBatchOutcome>
{
    static SendQueueBatchOutcome ISdkOutcome<SendQueueBatchOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ReceiveQueueOutcome(QueueReceiveResponse, ApiFailure) : ISdkOutcome<ReceiveQueueOutcome>
{
    static ReceiveQueueOutcome ISdkOutcome<ReceiveQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union QueueMutationOutcome(QueueMutation, ApiFailure) : ISdkOutcome<QueueMutationOutcome>
{
    static QueueMutationOutcome ISdkOutcome<QueueMutationOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union QueueReleaseOutcome(QueueReleaseResponse, ApiFailure) : ISdkOutcome<QueueReleaseOutcome>
{
    static QueueReleaseOutcome ISdkOutcome<QueueReleaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union QueueAckBatchOutcome(QueueAckBatchResponse, ApiFailure) : ISdkOutcome<QueueAckBatchOutcome>
{
    static QueueAckBatchOutcome ISdkOutcome<QueueAckBatchOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListQueueMessagesOutcome(QueueMessagesResponse, ApiFailure) : ISdkOutcome<ListQueueMessagesOutcome>
{
    static ListQueueMessagesOutcome ISdkOutcome<ListQueueMessagesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetQueueMessageOutcome(QueueMessageInfo, ApiFailure) : ISdkOutcome<GetQueueMessageOutcome>
{
    static GetQueueMessageOutcome ISdkOutcome<GetQueueMessageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ReplayQueueOutcome(QueueReplayResponse, ApiFailure) : ISdkOutcome<ReplayQueueOutcome>
{
    static ReplayQueueOutcome ISdkOutcome<ReplayQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PurgeQueueOutcome(QueuePurgeResponse, ApiFailure) : ISdkOutcome<PurgeQueueOutcome>
{
    static PurgeQueueOutcome ISdkOutcome<PurgeQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListChannelsOutcome(ChannelListResponse, ApiFailure) : ISdkOutcome<ListChannelsOutcome>
{
    static ListChannelsOutcome ISdkOutcome<ListChannelsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union BroadcastChannelOutcome(ChannelPublished, ApiFailure) : ISdkOutcome<BroadcastChannelOutcome>
{
    static BroadcastChannelOutcome ISdkOutcome<BroadcastChannelOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed record QueueImportResult(long Queues, long MessagesImported, long MessagesSkipped, long DedupKeysImported, long DedupKeysSkipped);

public readonly union ImportQueuesOutcome(QueueImportResult, ApiFailure) : ISdkOutcome<ImportQueuesOutcome>
{
    static ImportQueuesOutcome ISdkOutcome<ImportQueuesOutcome>.FromFailure(ApiFailure failure) => failure;
}
