#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;
namespace TerraScale.Guest.Wire;

public sealed record FilesGetInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("offset")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Offset { get; init; }
    [JsonPropertyName("length")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Length { get; init; }
}

public sealed record FilesGetOutput {
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("contentType")] public required string ContentType { get; init; }
    [JsonPropertyName("etag")] public required string Etag { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
}

public sealed record FilesHeadInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
}

public sealed record FilesHeadOutputValue {
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("contentType")] public required string ContentType { get; init; }
    [JsonPropertyName("etag")] public required string Etag { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
}

[JsonConverter(typeof(WireConverter<FilesHeadOutput, FilesHeadOutputValue?>))] public sealed record FilesHeadOutput(FilesHeadOutputValue? Value) : IWire<FilesHeadOutput, FilesHeadOutputValue?> { public static FilesHeadOutput From(FilesHeadOutputValue? value) => new(value); }

public sealed record FilesListInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("prefix")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Prefix { get; init; }
    [JsonPropertyName("limit")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Limit { get; init; }
    [JsonPropertyName("cursor")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Cursor { get; init; }
}

public sealed record FilesListOutputItemsItem {
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("contentType")] public required string ContentType { get; init; }
    [JsonPropertyName("etag")] public required string Etag { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
}

public sealed record FilesListOutput {
    [JsonPropertyName("items")] public required FilesListOutputItemsItem[] Items { get; init; }
    [JsonPropertyName("nextCursor")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NextCursor { get; init; }
}

public sealed record FilesDeleteInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
}

public sealed record FilesDeleteOutput {
    [JsonPropertyName("deleted")] public required bool Deleted { get; init; }
}

public sealed record QueuesSendInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("payload")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Payload { get; init; }
    [JsonPropertyName("delaySeconds")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? DelaySeconds { get; init; }
    [JsonPropertyName("dedupeKey")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DedupeKey { get; init; }
}

public sealed record QueuesSendOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("visibleAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VisibleAt { get; init; }
    [JsonPropertyName("deduplicated")] public required bool Deduplicated { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? State { get; init; }
}

public sealed record QueuesReceiveInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("max")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Max { get; init; }
    [JsonPropertyName("leaseSeconds")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? LeaseSeconds { get; init; }
}

public sealed record QueuesReceiveOutputMessagesItem {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("attempt")] public required long Attempt { get; init; }
    [JsonPropertyName("maxAttempts")] public required long MaxAttempts { get; init; }
    [JsonPropertyName("enqueuedAt")] public required string EnqueuedAt { get; init; }
    [JsonPropertyName("expiresAt")] public required string ExpiresAt { get; init; }
    [JsonPropertyName("lease")] public required string Lease { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
    [JsonPropertyName("lastError")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastError { get; init; }
}

public sealed record QueuesReceiveOutput {
    [JsonPropertyName("messages")] public required QueuesReceiveOutputMessagesItem[] Messages { get; init; }
}

public sealed record QueuesAckInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("lease")] public required string Lease { get; init; }
}

public sealed record QueuesAckOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("acked")] public required bool Acked { get; init; }
}

public sealed record QueuesRetryInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("lease")] public required string Lease { get; init; }
    [JsonPropertyName("delaySeconds")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? DelaySeconds { get; init; }
    [JsonPropertyName("error")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Error { get; init; }
}

public sealed record QueuesRetryOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("retried")] public required bool Retried { get; init; }
    [JsonPropertyName("attempt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Attempt { get; init; }
    [JsonPropertyName("visibleAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VisibleAt { get; init; }
    [JsonPropertyName("deadLettered")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? DeadLettered { get; init; }
    [JsonPropertyName("reason")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Reason { get; init; }
    [JsonPropertyName("attempts")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Attempts { get; init; }
}

public sealed record QueuesDeadLetterInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("lease")] public required string Lease { get; init; }
    [JsonPropertyName("reason")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Reason { get; init; }
}

public sealed record QueuesDeadLetterOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("deadLettered")] public required bool DeadLettered { get; init; }
    [JsonPropertyName("reason")] public required string Reason { get; init; }
    [JsonPropertyName("attempts")] public required long Attempts { get; init; }
}

public sealed record QueuesExtendInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("lease")] public required string Lease { get; init; }
    [JsonPropertyName("leaseSeconds")] public required double LeaseSeconds { get; init; }
}

public sealed record QueuesExtendOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("lease")] public required string Lease { get; init; }
    [JsonPropertyName("expiresAt")] public required string ExpiresAt { get; init; }
}

public sealed record JobsScheduleInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("export")] public required string Export { get; init; }
    [JsonPropertyName("payload")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Payload { get; init; }
    [JsonPropertyName("runAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? RunAt { get; init; }
    [JsonPropertyName("delaySeconds")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? DelaySeconds { get; init; }
    [JsonPropertyName("maxAttempts")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? MaxAttempts { get; init; }
    [JsonPropertyName("dedupeKey")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DedupeKey { get; init; }
}

public sealed record JobsScheduleOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("dueAt")] public required string DueAt { get; init; }
    [JsonPropertyName("deduplicated")] public required bool Deduplicated { get; init; }
}

public sealed record JobsCancelInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
}

public sealed record JobsCancelOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("cancelled")] public required bool Cancelled { get; init; }
    [JsonPropertyName("alreadyCancelled")] public required bool AlreadyCancelled { get; init; }
}

public sealed record JobsGetInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
}

public sealed record JobsGetOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("export")] public required string Export { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("dueAt")] public required string DueAt { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("attempts")] public required long Attempts { get; init; }
    [JsonPropertyName("maxAttempts")] public required long MaxAttempts { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("dedupeKey")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DedupeKey { get; init; }
    [JsonPropertyName("lastError")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastError { get; init; }
    [JsonPropertyName("finishedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FinishedAt { get; init; }
}

public sealed record AuthSessionInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
}

public sealed record AuthSessionOutputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record AuthSessionOutputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record AuthSessionOutput {
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AuthSessionOutputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AuthSessionOutputTenantValue? Tenant { get; init; }
}

public sealed record AuthFeatureInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
}

public sealed record AuthFeatureOutput {
    [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
}

public sealed record SecretsGetInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
}

public sealed record SecretsGetOutput {
    [JsonPropertyName("value")] public required string Value { get; init; }
}
