using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Sdk;

public sealed record CreateWebhookRequest(
    string Url,
    IReadOnlyList<string> Events,
    string? Description = null,
    bool? Enabled = null);

public sealed record UpdateWebhookRequest(
    string? Url = null,
    IReadOnlyList<string>? Events = null,
    bool? Enabled = null,
    string? Description = null);

public sealed record CreatedWebhookResponse(
    string Id,
    string ProjectId,
    string Url,
    string Secret,
    string SecretPrefix,
    IReadOnlyList<string> Events,
    bool Enabled,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WebhookInfo(
    string Id,
    string ProjectId,
    string Url,
    string? SecretPrefix,
    IReadOnlyList<string> Events,
    bool Enabled,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record WebhookDeliveryInfo(
    string Id,
    string WebhookId,
    string ProjectId,
    string EventId,
    string EventType,
    string Status,
    int AttemptCount,
    int MaxAttempts,
    int? LastStatusCode,
    string? LastError,
    long? LastDurationMs,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset CreatedAt)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record WebhookDeletedResponse(string Id, bool Deleted);

internal sealed record WebhookListResponse(IReadOnlyList<WebhookInfo> Webhooks);

internal sealed record WebhookDeliveryListResponse(IReadOnlyList<WebhookDeliveryInfo> Deliveries);
