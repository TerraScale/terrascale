using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed record QueueConfigureRequest(int? MaxAttempts = null, int? VisibilitySeconds = null);

public sealed record QueueSendRequest(
    JsonElement Body,
    int? DelayMs = null,
    DateTimeOffset? DeliverAt = null,
    string? DeduplicationId = null,
    string? Group = null,
    [property: System.Text.Json.Serialization.JsonIgnore] ReadOnlyMemory<byte> RawBodyUtf8 = default,
    string? Tenant = null);

public sealed record QueueBatchRequest(IReadOnlyList<QueueSendRequest> Messages);

public sealed record QueueReceiveRequest(int? Limit = null, int? WaitMs = null, int? VisibilitySeconds = null);

public sealed record QueueSettleRequest(string Id, string Lease, int? DelayMs = null, int? VisibilitySeconds = null, string? Error = null);

public sealed record QueueAckBatchItemRequest(string Id, string Lease);

public sealed record QueueAckBatchRequest(IReadOnlyList<QueueAckBatchItemRequest> Messages);

public sealed record QueueReplayRequest(string? Id = null, IReadOnlyList<string>? Ids = null, bool? All = null);

public sealed record QueuePurgeRequest(string State);

public sealed record QueueListResponse(IReadOnlyList<QueueStats> Queues, string? NextCursor = null);

public sealed record QueueBatchResponse(IReadOnlyList<QueueReceipt> Messages);

public sealed record QueueReceiveResponse(IReadOnlyList<QueueDelivery> Messages);

public sealed record QueueMessagesResponse(IReadOnlyList<QueueMessageInfo> Messages, string? NextCursor = null);

public sealed record QueueSettleResponse(string Id, DateTimeOffset? ExpiresAt = null);

public sealed record QueueAckBatchResponse(int Acknowledged, IReadOnlyList<string> Lost);

public sealed record QueueReplayResponse(long Replayed, IReadOnlyList<string> NotFound);

public sealed record QueuePurgeResponse(long Purged);

public sealed record QueueDeletedResponse(string Name, bool Deleted, long DeletedMessages);

public sealed record QueueImportResponse(
    long Queues,
    long MessagesImported,
    long MessagesSkipped,
    long DedupKeysImported,
    long DedupKeysSkipped);
