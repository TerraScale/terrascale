#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;
namespace TerraScale.Guest.Wire;

public sealed record ExportHandleToolInputCaller {
    [JsonPropertyName("app")] public required string App { get; init; }
}

public sealed record ExportHandleToolInputUserValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("email")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; init; }
}

public sealed record ExportHandleToolInputTenantValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("slug")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Slug { get; init; }
}

public sealed record ExportHandleToolInputInstance {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("calls")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Calls { get; init; }
    [JsonPropertyName("startedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAt { get; init; }
    [JsonPropertyName("key")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }
}

public sealed record ExportHandleToolInput {
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("caller")] public required ExportHandleToolInputCaller Caller { get; init; }
    [JsonPropertyName("user")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportHandleToolInputUserValue? User { get; init; }
    [JsonPropertyName("tenant")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportHandleToolInputTenantValue? Tenant { get; init; }
    [JsonPropertyName("instance")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExportHandleToolInputInstance? Instance { get; init; }
}

public sealed record ExportHandleToolOutput {
    [JsonPropertyName("result")] public required JsonElement Result { get; init; }
}
