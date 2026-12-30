#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;
namespace TerraScale.Guest.Wire;

public sealed record TelemetrySpanInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("startAgoUs")] public required long StartAgoUs { get; init; }
    [JsonPropertyName("durationUs")] public required long DurationUs { get; init; }
    [JsonPropertyName("parent")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Parent { get; init; }
    [JsonPropertyName("attributes")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Attributes { get; init; }
}

public sealed record TelemetrySpanOutput {
    [JsonPropertyName("accepted")] public required bool Accepted { get; init; }
}

public sealed record ExportHandleInputUploadsItem {
    [JsonPropertyName("field")] public required string Field { get; init; }
    [JsonPropertyName("fileName")] public required string FileName { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("contentType")] public required string ContentType { get; init; }
}

public sealed record ExportHandleInputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record ExportHandleInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportHandleInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportHandleInput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("method")] public required string Method { get; init; }
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("query")] public required string Query { get; init; }
    [JsonPropertyName("headers")] public required string[][] Headers { get; init; }
    [JsonPropertyName("cookies")] public required JsonElement Cookies { get; init; }
    [JsonPropertyName("host")] public required string Host { get; init; }
    [JsonPropertyName("scheme")] public required string Scheme { get; init; }
    [JsonPropertyName("mount")] public required string Mount { get; init; }
    [JsonPropertyName("ip")] public required string Ip { get; init; }
    [JsonPropertyName("app")] public required string App { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("uploads")] public required ExportHandleInputUploadsItem[] Uploads { get; init; }
    [JsonPropertyName("fields")] public required JsonElement Fields { get; init; }
    [JsonPropertyName("time")] public required string Time { get; init; }
    [JsonPropertyName("sharedAssets")] public required JsonElement SharedAssets { get; init; }
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportHandleInputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportHandleInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportHandleInputInstance? Instance { get; init; }
}

public sealed record ExportHandleOutputCookiesItem {
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("value")] public required string Value { get; init; }
    [JsonPropertyName("path")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Path { get; init; }
    [JsonPropertyName("domain")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Domain { get; init; }
    [JsonPropertyName("maxAge")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? MaxAge { get; init; }
    [JsonPropertyName("httpOnly")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? HttpOnly { get; init; }
    [JsonPropertyName("secure")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Secure { get; init; }
    [JsonPropertyName("sameSite")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SameSite { get; init; }
}

public sealed record ExportHandleOutput {
    [JsonPropertyName("status")] public required long Status { get; init; }
    [JsonPropertyName("headers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[][]? Headers { get; init; }
    [JsonPropertyName("cookies")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportHandleOutputCookiesItem[]? Cookies { get; init; }
    [JsonPropertyName("directive")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Directive { get; init; }
}

public sealed record ExportBeforeUploadInputUploadsItem {
    [JsonPropertyName("field")] public required string Field { get; init; }
    [JsonPropertyName("fileName")] public required string FileName { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("contentType")] public required string ContentType { get; init; }
}

public sealed record ExportBeforeUploadInputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record ExportBeforeUploadInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportBeforeUploadInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportBeforeUploadInput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("method")] public required string Method { get; init; }
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("query")] public required string Query { get; init; }
    [JsonPropertyName("headers")] public required string[][] Headers { get; init; }
    [JsonPropertyName("cookies")] public required JsonElement Cookies { get; init; }
    [JsonPropertyName("host")] public required string Host { get; init; }
    [JsonPropertyName("scheme")] public required string Scheme { get; init; }
    [JsonPropertyName("mount")] public required string Mount { get; init; }
    [JsonPropertyName("ip")] public required string Ip { get; init; }
    [JsonPropertyName("app")] public required string App { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("uploads")] public required ExportBeforeUploadInputUploadsItem[] Uploads { get; init; }
    [JsonPropertyName("fields")] public required JsonElement Fields { get; init; }
    [JsonPropertyName("time")] public required string Time { get; init; }
    [JsonPropertyName("sharedAssets")] public required JsonElement SharedAssets { get; init; }
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportBeforeUploadInputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportBeforeUploadInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportBeforeUploadInputInstance? Instance { get; init; }
}

public sealed record ExportBeforeUploadOutputCookiesItem {
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("value")] public required string Value { get; init; }
    [JsonPropertyName("path")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Path { get; init; }
    [JsonPropertyName("domain")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Domain { get; init; }
    [JsonPropertyName("maxAge")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? MaxAge { get; init; }
    [JsonPropertyName("httpOnly")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? HttpOnly { get; init; }
    [JsonPropertyName("secure")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Secure { get; init; }
    [JsonPropertyName("sameSite")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SameSite { get; init; }
}

public sealed record ExportBeforeUploadOutput {
    [JsonPropertyName("status")] public required long Status { get; init; }
    [JsonPropertyName("headers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[][]? Headers { get; init; }
    [JsonPropertyName("cookies")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportBeforeUploadOutputCookiesItem[]? Cookies { get; init; }
    [JsonPropertyName("directive")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Directive { get; init; }
}

public sealed record ExportOnWsConnectInputUploadsItem {
    [JsonPropertyName("field")] public required string Field { get; init; }
    [JsonPropertyName("fileName")] public required string FileName { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("contentType")] public required string ContentType { get; init; }
}

public sealed record ExportOnWsConnectInputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record ExportOnWsConnectInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportOnWsConnectInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportOnWsConnectInput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("method")] public required string Method { get; init; }
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("query")] public required string Query { get; init; }
    [JsonPropertyName("headers")] public required string[][] Headers { get; init; }
    [JsonPropertyName("cookies")] public required JsonElement Cookies { get; init; }
    [JsonPropertyName("host")] public required string Host { get; init; }
    [JsonPropertyName("scheme")] public required string Scheme { get; init; }
    [JsonPropertyName("mount")] public required string Mount { get; init; }
    [JsonPropertyName("ip")] public required string Ip { get; init; }
    [JsonPropertyName("app")] public required string App { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("uploads")] public required ExportOnWsConnectInputUploadsItem[] Uploads { get; init; }
    [JsonPropertyName("fields")] public required JsonElement Fields { get; init; }
    [JsonPropertyName("time")] public required string Time { get; init; }
    [JsonPropertyName("sharedAssets")] public required JsonElement SharedAssets { get; init; }
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsConnectInputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsConnectInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsConnectInputInstance? Instance { get; init; }
}

public sealed record ExportOnWsConnectOutputCookiesItem {
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("value")] public required string Value { get; init; }
    [JsonPropertyName("path")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Path { get; init; }
    [JsonPropertyName("domain")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Domain { get; init; }
    [JsonPropertyName("maxAge")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? MaxAge { get; init; }
    [JsonPropertyName("httpOnly")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? HttpOnly { get; init; }
    [JsonPropertyName("secure")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Secure { get; init; }
    [JsonPropertyName("sameSite")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SameSite { get; init; }
}

public sealed record ExportOnWsConnectOutput {
    [JsonPropertyName("status")] public required long Status { get; init; }
    [JsonPropertyName("headers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[][]? Headers { get; init; }
    [JsonPropertyName("cookies")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsConnectOutputCookiesItem[]? Cookies { get; init; }
    [JsonPropertyName("directive")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Directive { get; init; }
}

public sealed record ExportOnWsMessageInputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record ExportOnWsMessageInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportOnWsMessageInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportOnWsMessageInput {
    [JsonPropertyName("connection")] public required string Connection { get; init; }
    [JsonPropertyName("rooms")] public required string[] Rooms { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
    [JsonPropertyName("binary")] public required bool Binary { get; init; }
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsMessageInputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsMessageInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsMessageInputInstance? Instance { get; init; }
}

public sealed record ExportOnWsMessageOutput {
    [JsonPropertyName("actions")] public required JsonElement[] Actions { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
    [JsonPropertyName("parts")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long[]? Parts { get; init; }
}

public sealed record ExportOnWsCloseInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportOnWsCloseInput {
    [JsonPropertyName("connection")] public required string Connection { get; init; }
    [JsonPropertyName("rooms")] public required string[] Rooms { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
    [JsonPropertyName("code")] public required long Code { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnWsCloseInputInstance? Instance { get; init; }
}

public sealed record ExportOnWsCloseOutput {
    [JsonPropertyName("actions")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Actions { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
    [JsonPropertyName("parts")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long[]? Parts { get; init; }
}

public sealed record ExportRenderInputChangesItem {
    [JsonPropertyName("database")] public required string Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("op")] public required string Op { get; init; }
}

public sealed record ExportRenderInputMessage {
    [JsonPropertyName("event")] public required string Event { get; init; }
    [JsonPropertyName("data")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Data { get; init; }
}

public sealed record ExportRenderInputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record ExportRenderInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportRenderInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportRenderInput {
    [JsonPropertyName("event")] public required string Event { get; init; }
    [JsonPropertyName("changes")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportRenderInputChangesItem[]? Changes { get; init; }
    [JsonPropertyName("message")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportRenderInputMessage? Message { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("query")] public required string Query { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportRenderInputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportRenderInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportRenderInputInstance? Instance { get; init; }
    [JsonPropertyName("room")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Room { get; init; }
}

public sealed record ExportRenderOutput {
    [JsonPropertyName("events")] public required JsonElement[] Events { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
}

public sealed record ExportTransformInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportTransformInput {
    [JsonPropertyName("event")] public required string Event { get; init; }
    [JsonPropertyName("data")] public required string Data { get; init; }
    [JsonPropertyName("index")] public required long Index { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportTransformInputInstance? Instance { get; init; }
}

public sealed record ExportTransformOutput {
    [JsonPropertyName("events")] public required JsonElement[] Events { get; init; }
    [JsonPropertyName("state")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? State { get; init; }
    [JsonPropertyName("done")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Done { get; init; }
}

public sealed record ExportOnQueueMessageInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportOnQueueMessageInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportOnQueueMessageInput {
    [JsonPropertyName("queue")] public required string Queue { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("attempt")] public required long Attempt { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnQueueMessageInputInstance? Instance { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnQueueMessageInputTenantValue? Tenant { get; init; }
}

public sealed record ExportOnQueueMessageOutput {
    [JsonPropertyName("ok")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Ok { get; init; }
}

public sealed record ExportOnJobInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportOnJobInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportOnJobInput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("export")] public required string Export { get; init; }
    [JsonPropertyName("attempt")] public required long Attempt { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("dueAt")] public required string DueAt { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnJobInputInstance? Instance { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnJobInputTenantValue? Tenant { get; init; }
}

public sealed record ExportOnJobOutput {
    [JsonPropertyName("ok")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Ok { get; init; }
}

public sealed record ExportOnCronInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportOnCronInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportOnCronInput {
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("scheduledAt")] public required string ScheduledAt { get; init; }
    [JsonPropertyName("attempt")] public required long Attempt { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnCronInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnCronInputInstance? Instance { get; init; }
}

public sealed record ExportOnCronOutput {
    [JsonPropertyName("ok")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Ok { get; init; }
}

public sealed record ExportOnStartInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportOnStartInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportOnStartInput {
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportOnStartInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("instance")] public required ExportOnStartInputInstance Instance { get; init; }
}

public sealed record ExportOnStartOutput {
    [JsonPropertyName("ok")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Ok { get; init; }
}

public sealed record ExportOnStopInput {
    [JsonPropertyName("reason")] public required string Reason { get; init; }
}

public sealed record ExportOnStopOutput {
    [JsonPropertyName("ok")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Ok { get; init; }
}

public sealed record ExportPaymentQuoteInputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record ExportPaymentQuoteInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportPaymentQuoteInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportPaymentQuoteInput {
    [JsonPropertyName("reference")] public required string Reference { get; init; }
    [JsonPropertyName("page")] public required string Page { get; init; }
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportPaymentQuoteInputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportPaymentQuoteInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportPaymentQuoteInputInstance? Instance { get; init; }
}

public sealed record ExportPaymentQuoteOutput {
    [JsonPropertyName("reference")] public required string Reference { get; init; }
    [JsonPropertyName("amount")] public required long Amount { get; init; }
    [JsonPropertyName("currency")] public required string Currency { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("language")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Language { get; init; }
    [JsonPropertyName("status")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Status { get; init; }
}

public sealed record ExportPaymentConfirmInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportPaymentConfirmInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportPaymentConfirmInput {
    [JsonPropertyName("reference")] public required string Reference { get; init; }
    [JsonPropertyName("receipt")] public required string Receipt { get; init; }
    [JsonPropertyName("amount")] public required long Amount { get; init; }
    [JsonPropertyName("currency")] public required string Currency { get; init; }
    [JsonPropertyName("mode")] public required string Mode { get; init; }
    [JsonPropertyName("userId")] public required string UserId { get; init; }
    [JsonPropertyName("page")] public required string Page { get; init; }
    [JsonPropertyName("invocationId")] public required string InvocationId { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportPaymentConfirmInputInstance? Instance { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportPaymentConfirmInputTenantValue? Tenant { get; init; }
}

public sealed record ExportPaymentConfirmOutput {
    [JsonPropertyName("status")] public required long Status { get; init; }
    [JsonPropertyName("reference")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Reference { get; init; }
    [JsonPropertyName("receipt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Receipt { get; init; }
    [JsonPropertyName("amount")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Amount { get; init; }
    [JsonPropertyName("currency")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Currency { get; init; }
}

public sealed record ExportDescribeManifestInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportDescribeManifestInput {
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportDescribeManifestInputInstance? Instance { get; init; }
}

public sealed record ExportDescribeManifestOutput {
    [JsonPropertyName("menu")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Menu { get; init; }
    [JsonPropertyName("permissions")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Permissions { get; init; }
    [JsonPropertyName("tools")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Tools { get; init; }
}
