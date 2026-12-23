using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

public sealed record CreateWebhookRequest(
    string Url,
    IReadOnlyList<string> Events,
    string? Description = null,
    bool? Enabled = null,
    string? Database = null);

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
    DateTimeOffset UpdatedAt)
{
    public string? Database { get; init; }

    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Id), Id),
        (nameof(ProjectId), ProjectId),
        (nameof(Url), Url),
        (nameof(Secret), SdkRedaction.Secret(Secret)),
        (nameof(SecretPrefix), SecretPrefix),
        (nameof(Events), Events),
        (nameof(Enabled), Enabled),
        (nameof(Description), Description),
        (nameof(CreatedAt), CreatedAt),
        (nameof(UpdatedAt), UpdatedAt),
        (nameof(Database), Database));
}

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
    public string? Database { get; init; }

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

internal sealed record WebhookDeliveryListResponse(IReadOnlyList<WebhookDeliveryInfo> Deliveries, string? NextCursor = null);

public sealed record RotatedWebhookSecret(string Id, string Secret, string SecretPrefix, DateTimeOffset PreviousSecretExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Id), Id),
        (nameof(Secret), SdkRedaction.Secret(Secret)),
        (nameof(SecretPrefix), SecretPrefix),
        (nameof(PreviousSecretExpiresAt), PreviousSecretExpiresAt));
}

public static class WebhookEventTypes
{
    public const string DocumentCreated = "document.created";

    public const string DocumentUpdated = "document.updated";

    public const string DocumentDeleted = "document.deleted";

    public const string FileUploaded = "file.uploaded";

    public const string FileDeleted = "file.deleted";

    public const string BackupCompleted = "backup.completed";

    public const string BackupFailed = "backup.failed";

    public const string BackupRestored = "backup.restored";

    public const string BackupDeleted = "backup.deleted";

    public const string DatabaseCreated = "database.created";

    public const string DatabaseDeleted = "database.deleted";

    public const string CollectionCreated = "collection.created";

    public const string CollectionDeleted = "collection.deleted";

    public const string ProjectDeleted = "project.deleted";

    public const string BillingUpdated = "billing.updated";

    public const string UsageThreshold = "usage.threshold";

    public const string Ping = "webhook.ping";

    public static IReadOnlyList<string> DatabaseScoped { get; } =
    [
        DocumentCreated,
        DocumentUpdated,
        DocumentDeleted,
        CollectionCreated,
        CollectionDeleted,
        BackupCompleted,
        BackupFailed,
        BackupRestored,
        BackupDeleted,
        DatabaseDeleted,
    ];
}

public static class WebhookDeliveryStatuses
{
    public const string Pending = "pending";

    public const string Retrying = "retrying";

    public const string Delivered = "delivered";

    public const string Failed = "failed";
}
