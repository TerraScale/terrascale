using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed record QueueStats(
    string Name,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    DateTimeOffset? OldestAt,
    int MaxAttempts,
    int VisibilitySeconds,
    long Enqueued,
    long Acknowledged);

public sealed record QueueListResponse(IReadOnlyList<QueueStats> Queues);

public sealed record QueueConfiguration(int? MaxAttempts = null, int? VisibilitySeconds = null);

public sealed record QueueSendOptions(
    TimeSpan? Delay = null,
    DateTimeOffset? DeliverAt = null,
    string? DeduplicationId = null,
    string? Group = null);

public sealed record QueueBatchMessage(JsonElement Body, QueueSendOptions? Options = null);

public sealed record QueueSent(string Id, bool Duplicate);

public sealed record QueueBatchResponse(IReadOnlyList<QueueSent> Messages);

public sealed record QueueReceiveOptions(int Limit = 1, TimeSpan? Wait = null, TimeSpan? Visibility = null);

public sealed record QueueDelivery(
    string Id,
    JsonElement Body,
    string? Group,
    int Attempt,
    DateTimeOffset EnqueuedAt,
    string Lease,
    DateTimeOffset ExpiresAt)
{
    public T? BodyAs<T>(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return Body.Deserialize(typeInfo);
    }
}

public sealed record QueueReceiveResponse(IReadOnlyList<QueueDelivery> Messages);

public sealed record QueueMutation(string Id, DateTimeOffset? ExpiresAt = null);

public sealed record QueueDeadMessage(string Id, JsonElement Body, string? Group, int Attempt, DateTimeOffset EnqueuedAt);

public sealed record QueueDeadResponse(IReadOnlyList<QueueDeadMessage> Messages);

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
    string? Group = null);

internal sealed record QueueBatchWire(IReadOnlyList<QueueSendWire> Messages);

internal sealed record QueueReceiveWire(int? Limit = null, int? WaitMs = null, int? VisibilitySeconds = null);

internal sealed record QueueSettleWire(string Id, string Lease, long? DelayMs = null, int? VisibilitySeconds = null);

internal sealed record QueueReplayWire(string Id);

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

public readonly union ConfigureQueueOutcome(QueueStats, ApiFailure) : ISdkOutcome<ConfigureQueueOutcome>
{
    static ConfigureQueueOutcome ISdkOutcome<ConfigureQueueOutcome>.FromFailure(ApiFailure failure) => failure;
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

public readonly union ListDeadQueueOutcome(QueueDeadResponse, ApiFailure) : ISdkOutcome<ListDeadQueueOutcome>
{
    static ListDeadQueueOutcome ISdkOutcome<ListDeadQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListChannelsOutcome(ChannelListResponse, ApiFailure) : ISdkOutcome<ListChannelsOutcome>
{
    static ListChannelsOutcome ISdkOutcome<ListChannelsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union BroadcastChannelOutcome(ChannelPublished, ApiFailure) : ISdkOutcome<BroadcastChannelOutcome>
{
    static BroadcastChannelOutcome ISdkOutcome<BroadcastChannelOutcome>.FromFailure(ApiFailure failure) => failure;
}
