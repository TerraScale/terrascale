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
    [property: System.Text.Json.Serialization.JsonIgnore] ReadOnlyMemory<byte> RawBodyUtf8 = default);

public sealed record QueueBatchRequest(IReadOnlyList<QueueSendRequest> Messages);

public sealed record QueueReceiveRequest(int? Limit = null, int? WaitMs = null, int? VisibilitySeconds = null);

public sealed record QueueSettleRequest(string Id, string Lease, int? DelayMs = null, int? VisibilitySeconds = null);

public sealed record QueueReplayRequest(string Id);

public sealed record QueueListResponse(IReadOnlyList<QueueStats> Queues);

public sealed record QueueBatchResponse(IReadOnlyList<QueueReceipt> Messages);

public sealed record QueueReceiveResponse(IReadOnlyList<QueueDelivery> Messages);

public sealed record QueueDeadResponse(IReadOnlyList<QueueDeadMessage> Messages);

public sealed record QueueSettleResponse(string Id, DateTimeOffset? ExpiresAt = null);

public sealed record QueueReplayResponse(string Id);
