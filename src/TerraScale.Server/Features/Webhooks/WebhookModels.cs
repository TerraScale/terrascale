using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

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

    public const string BillingUpdated = "billing.updated";

    public const string UsageThreshold = "usage.threshold";

    public const string AppAlert = "app.alert";

    public const string Ping = "webhook.ping";

    public static IReadOnlyList<string> Subscribable { get; } =
    [
        DocumentCreated,
        DocumentUpdated,
        DocumentDeleted,
        FileUploaded,
        FileDeleted,
        BackupCompleted,
        BackupFailed,
        BackupRestored,
        BackupDeleted,
        DatabaseCreated,
        DatabaseDeleted,
        CollectionCreated,
        CollectionDeleted,
        BillingUpdated,
        UsageThreshold,
        AppAlert,
    ];

    public static IReadOnlyList<string> Collection { get; } = [CollectionCreated, CollectionDeleted];

    public static IReadOnlyList<string> Document { get; } = [DocumentCreated, DocumentUpdated, DocumentDeleted];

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

    public static bool IsDatabaseScoped(string eventType) => DatabaseScoped.Contains(eventType, StringComparer.Ordinal);

    public static bool IsSubscribable(string eventType) => Subscribable.Contains(eventType, StringComparer.Ordinal);
}

public static class WebhookDeliveryStatus
{
    public const string Pending = "pending";

    public const string Retrying = "retrying";

    public const string Delivered = "delivered";

    public const string Failed = "failed";

    public static bool IsOpen(string status) => status is Pending or Retrying;
}

public sealed record CreateWebhookRequest(
    string Url,
    IReadOnlyList<string> Events,
    string? Description = null,
    bool Enabled = true,
    string? Database = null);

public sealed record UpdateWebhookRequest(
    string? Url = null,
    IReadOnlyList<string>? Events = null,
    bool? Enabled = null,
    string? Description = null,
    string? Database = null);

public sealed record WebhookInfo(
    string Id,
    string ProjectId,
    string Url,
    string SecretPrefix,
    IReadOnlyList<string> Events,
    bool Enabled,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Database = null);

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
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Database = null);

public sealed record WebhookListResponse(IReadOnlyList<WebhookInfo> Webhooks);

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
    DateTimeOffset CreatedAt);

public sealed record WebhookDeliveryListResponse(IReadOnlyList<WebhookDeliveryInfo> Deliveries)
{
    public string? NextCursor { get; init; }
}

public sealed record RotatedWebhookSecretResponse(string Id, string Secret, string SecretPrefix, DateTimeOffset PreviousSecretExpiresAt);

public sealed record WebhookEventEnvelope<TData>(string Id, string Type, string ProjectId, DateTimeOffset CreatedAt, TData Data);

public sealed record DocumentEventData(
    string Database,
    string Collection,
    string DocumentId,
    IReadOnlyDictionary<string, JsonElement>? Document,
    bool Truncated);

public sealed record FileEventData(string Bucket, string Key, long? SizeBytes, string? TenantId = null);

public sealed record BackupEventData(string DatabaseId, string ObjectKey, long RawBytes, long CompressedBytes, string RawSha256);

public sealed record LifecycleEventData(
    string? Database = null,
    string? Collection = null,
    string? BackupId = null,
    long? RestoreEpoch = null,
    string? Reason = null);

public sealed record BillingEventData(string UserId, string PlanSlug, string Status);

public sealed record UsageThresholdEventData(
    string UserId,
    string? ProjectId,
    string Resource,
    string PlanSlug,
    int Percent,
    long Used,
    long Limit,
    string Period,
    bool AssignedPlan);

public sealed record PingEventData(string WebhookId, string Message);

public sealed record WebhookRecord(
    string Id,
    string ProjectId,
    string Url,
    string SecretEnc,
    string SecretPrefix,
    IReadOnlyList<string> Events,
    bool Enabled,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public string? PreviousSecretEnc { get; init; }

    public DateTimeOffset? PreviousSecretExpiresAt { get; init; }

    public string? CreatedBy { get; init; }

    public CredentialAuthor? Author { get; init; }

    public IReadOnlyDictionary<string, long>? ListeningHlc { get; init; }

    public long LastWriteHlc { get; init; }

    public string? Database { get; init; }

    public bool Subscribes(string eventType) => Enabled && Events.Contains(eventType, StringComparer.Ordinal);

    public bool Receives(string eventType, string? database) =>
        Subscribes(eventType)
        && (Database is null
            ? !Databases.TenantAccess.IsTenantHandle(database)
            : string.Equals(Database, database, StringComparison.Ordinal));

    public long ListeningSince(string eventType) =>
        ListeningHlc is { } map && map.TryGetValue(eventType, out var since) ? since : LastWriteHlc;

    public WebhookInfo ToInfo() => new(Id, ProjectId, Url, SecretPrefix, Events, Enabled, Description, CreatedAt, UpdatedAt, Database);
}

public sealed record WebhookDeliveryRecord(
    string Id,
    string WebhookId,
    string ProjectId,
    string OriginNode,
    string EventId,
    string EventType,
    string Payload,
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
    public string? LeaseOwner { get; init; }

    public DateTimeOffset? LeaseUntil { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public WebhookDeliveryInfo ToInfo() => new(
        Id,
        WebhookId,
        ProjectId,
        EventId,
        EventType,
        Status,
        AttemptCount,
        MaxAttempts,
        LastStatusCode,
        LastError,
        LastDurationMs,
        WebhookDeliveryStatus.IsOpen(Status) ? NextAttemptAt : null,
        DeliveredAt,
        CreatedAt);
}

public sealed record NewWebhookDelivery(
    string Id,
    string WebhookId,
    string ProjectId,
    string OriginNode,
    string EventId,
    string EventType,
    string Payload,
    int MaxAttempts,
    DateTimeOffset NextAttemptAt);

public sealed record WebhookHookRef(string WebhookId, string ProjectId);

public sealed record WebhookDueDelivery(string Id, string WebhookId, string ProjectId, DateTimeOffset? NextAttemptAt)
{
    public WebhookDeliveryRecord? Record { get; init; }
}

public sealed record WebhookAttemptUpdate(
    string Status,
    int AttemptCount,
    int? LastStatusCode,
    string? LastError,
    long DurationMs,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? DeliveredAt);

public readonly record struct WebhookInvalid(string Message);

public readonly record struct WebhookNotFound(string Message);

public readonly record struct WebhookDatabaseNotFound(string Message);

public readonly record struct WebhookLimitExceeded(string Message);

public readonly record struct WebhookStorageFailure(string Message);

public readonly record struct WebhookLeaseLost(string DeliveryId);

public readonly record struct WebhookStoreReady(int Collections);

public readonly record struct SsrfAllowed(Uri Uri);

public readonly record struct SsrfBlocked(string Reason);

public readonly record struct SsrfResolved(IReadOnlyList<IPAddress> Addresses);

public readonly record struct WebhookAttemptDelivered(int StatusCode, long DurationMs);

public readonly record struct WebhookAttemptRejected(int StatusCode, string Body, long DurationMs)
{
    public TimeSpan? RetryAfter { get; init; }
}

public readonly record struct WebhookAttemptErrored(string Error, long DurationMs)
{
    public bool Permanent { get; init; }
}

public readonly record struct WebhookRateLimited(string Message, TimeSpan RetryAfter);

public readonly union SsrfCheckOutcome(SsrfAllowed, SsrfBlocked);

public readonly union SsrfResolveOutcome(SsrfResolved, SsrfBlocked);

public readonly union WebhookCreateOutcome(CreatedWebhookResponse, WebhookInvalid, WebhookDatabaseNotFound, WebhookLimitExceeded, WebhookStorageFailure);

public readonly union WebhookLookupOutcome(WebhookInfo, WebhookNotFound, WebhookStorageFailure);

public readonly union WebhookUpdateOutcome(WebhookInfo, WebhookInvalid, WebhookNotFound, WebhookStorageFailure);

public readonly union WebhookListOutcome(WebhookListResponse, WebhookStorageFailure);

public readonly union WebhookDeleteOutcome(DeletedResponse, WebhookNotFound, WebhookStorageFailure);

public readonly union WebhookDeliveryListOutcome(WebhookDeliveryListResponse, WebhookNotFound, WebhookStorageFailure);

public readonly union WebhookTestOutcome(WebhookDeliveryInfo, WebhookNotFound, WebhookRateLimited, WebhookStorageFailure);

public readonly union WebhookRotateOutcome(RotatedWebhookSecretResponse, WebhookNotFound, WebhookStorageFailure);

public readonly union WebhookRedeliverOutcome(WebhookDeliveryInfo, WebhookNotFound, WebhookInvalid, WebhookStorageFailure);

public readonly union WebhookStoreInitOutcome(WebhookStoreReady, WebhookStorageFailure);

public readonly union WebhookRecordOutcome(WebhookRecord, WebhookNotFound, WebhookStorageFailure);

public readonly union WebhookRecordsOutcome(IReadOnlyList<WebhookRecord>, WebhookStorageFailure);

public readonly union WebhookCountOutcome(long, WebhookStorageFailure);

public readonly union WebhookDeliveryOutcome(WebhookDeliveryRecord, WebhookLeaseLost, WebhookNotFound, WebhookStorageFailure);

public readonly union WebhookDeliveriesOutcome(IReadOnlyList<WebhookDeliveryRecord>, WebhookStorageFailure);

public readonly union WebhookPruneOutcome(int, WebhookStorageFailure);

public readonly union WebhookBatchOutcome(int, WebhookStorageFailure);

public readonly record struct WebhookDeliveriesInserted(int Inserted, int Rejected, string? Rejection)
{
    public IReadOnlyList<WebhookDeliveryRecord>? Records { get; init; }
}

public readonly union WebhookInsertOutcome(WebhookDeliveriesInserted, WebhookStorageFailure);

public readonly union WebhookDueDeliveriesOutcome(IReadOnlyList<WebhookDueDelivery>, WebhookStorageFailure);

public readonly union WebhookOriginsOutcome(IReadOnlyList<string>, WebhookStorageFailure);

public readonly union WebhookAttemptOutcome(WebhookAttemptDelivered, WebhookAttemptRejected, WebhookAttemptErrored);

public static class WebhookListening
{
    private const int LogicalBits = 16;

    public static long FromTime(DateTimeOffset time) => time.ToUnixTimeMilliseconds() << LogicalBits;

    public static DateTimeOffset ToTime(long hlc) => DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, hlc >> LogicalBits));
}

public static class WebhookPayloads
{
    public static string NewEventId(DateTimeOffset now) => $"evt_{Ulid.NewUlid(now)}";

    public static string NewDeliveryId(DateTimeOffset now) => Ulid.NewUlid(now).ToString();

    public static string DeliveryIdFloor(DateTimeOffset at) => DeliveryIdBound(at, 0x00);

    public static string DeliveryIdCeiling(DateTimeOffset at) => DeliveryIdBound(at, 0xFF);

    public static bool IsDeterministic(string deliveryId, string webhookId, string eventId) =>
        Ulid.TryParse(deliveryId, out var parsed)
        && string.Equals(deliveryId, DeliveryIdFor(webhookId, eventId, parsed.Time), StringComparison.Ordinal);

    private static string DeliveryIdBound(DateTimeOffset at, byte fill)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes.Fill(fill);
        var milliseconds = Math.Max(0, at.ToUnixTimeMilliseconds());
        for (var i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(milliseconds & 0xFF);
            milliseconds >>= 8;
        }

        return new Ulid(bytes).ToString();
    }

    public static string DeliveryIdFor(string webhookId, string eventId, DateTimeOffset occurredAt)
    {
        Span<byte> bytes = stackalloc byte[16];
        var milliseconds = Math.Max(0, occurredAt.ToUnixTimeMilliseconds());
        for (var i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(milliseconds & 0xFF);
            milliseconds >>= 8;
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{webhookId}\n{eventId}"), digest);
        digest[..10].CopyTo(bytes[6..]);
        return new Ulid(bytes).ToString();
    }

    public static string Serialize<TData>(string eventId, string eventType, string projectId, DateTimeOffset createdAt, TData data) =>
        JsonSerializer.Serialize(
            new WebhookEventEnvelope<TData>(eventId, eventType, projectId, createdAt, data),
            TerraScale.Server.Infrastructure.ServerJson.Options);
}
