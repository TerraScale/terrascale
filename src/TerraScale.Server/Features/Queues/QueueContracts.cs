using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed record QueueConfigureRequest(int? MaxAttempts = null, int? VisibilitySeconds = null,
    bool? Paused = null, int? DeduplicationSeconds = null, bool? ContentDeduplication = null, int? MaxInFlight = null, QueueRateLimit? RateLimit = null, bool? DropExpired = null);

public sealed record TopicSubscribeRequest(JsonElement? Filter = null);

public sealed record TopicPublishResponse(IReadOnlyList<TopicDelivery> Queues);

public sealed record TopicBatchResponse(IReadOnlyList<TopicPublishResponse> Messages);

public sealed record TopicListResponse(IReadOnlyList<QueueTopic> Topics);

public sealed record QueueSendRequest(
    JsonElement Body,
    int? DelayMs = null,
    DateTimeOffset? DeliverAt = null,
    string? DeduplicationId = null,
    string? Group = null,
    [property: System.Text.Json.Serialization.JsonIgnore] ReadOnlyMemory<byte> RawBodyUtf8 = default,
    string? Tenant = null,
    int? Priority = null,
    long? ExpiresInMs = null,
    string? OnDuplicate = null);

public sealed record QueueBatchRequest(IReadOnlyList<QueueSendRequest> Messages);

public sealed record QueueReceiveRequest(int? Limit = null, int? WaitMs = null, int? VisibilitySeconds = null, IReadOnlyList<QueueAckBatchItemRequest>? Ack = null);

public sealed record QueueSettleRequest(string Id, string Lease, int? DelayMs = null, int? VisibilitySeconds = null, string? Error = null);

public sealed record QueueAckBatchItemRequest(string Id, string Lease);

public sealed record QueueAckBatchRequest(IReadOnlyList<QueueAckBatchItemRequest> Messages);

public sealed record QueueReplayRequest(string? Id = null, IReadOnlyList<string>? Ids = null, bool? All = null);

public sealed record QueuePurgeRequest(string State, int? OlderThanSeconds = null, int? Limit = null);

public sealed record QueueListResponse(IReadOnlyList<QueueStats> Queues, string? NextCursor = null);

public sealed record QueueBatchResponse(IReadOnlyList<QueueReceipt> Messages);

public sealed record QueueReceiveResponse(IReadOnlyList<QueueDelivery> Messages, int? Acknowledged = null, IReadOnlyList<string>? Lost = null);

public sealed record QueueMessagesResponse(IReadOnlyList<QueueMessageInfo> Messages, string? NextCursor = null);

public sealed record QueueSettleResponse(string Id, DateTimeOffset? ExpiresAt = null);

public sealed record QueueReleaseResponse(int Released, IReadOnlyList<string> Lost);

public sealed record QueueAckBatchResponse(int Acknowledged, IReadOnlyList<string> Lost);

public sealed record QueueReplayResponse(long Replayed, IReadOnlyList<string> NotFound);

public sealed record QueuePurgeResponse(long Purged, bool? More = null);

public sealed record QueueDeletedResponse(string Name, bool Deleted, long DeletedMessages);

public sealed record QueueImportResponse(
    long Queues,
    long MessagesImported,
    long MessagesSkipped,
    long DedupKeysImported,
    long DedupKeysSkipped);
