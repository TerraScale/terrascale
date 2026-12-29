#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;
namespace TerraScale.Guest.Wire;

public sealed record HttpFetchFetchInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("url")] public required string Url { get; init; }
    [JsonPropertyName("method")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Method { get; init; }
    [JsonPropertyName("headers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[][]? Headers { get; init; }
    [JsonPropertyName("timeoutMs")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? TimeoutMs { get; init; }
    [JsonPropertyName("clientCertificate")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ClientCertificate { get; init; }
    [JsonPropertyName("secretHeaders")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[][]? SecretHeaders { get; init; }
}

public sealed record HttpFetchFetchOutput {
    [JsonPropertyName("status")] public required long Status { get; init; }
    [JsonPropertyName("headers")] public required string[][] Headers { get; init; }
}

public sealed record CryptoSignXmlInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("certificate")] public required string Certificate { get; init; }
    [JsonPropertyName("referenceId")] public required string ReferenceId { get; init; }
    [JsonPropertyName("algorithm")] public required string Algorithm { get; init; }
}

public sealed record CryptoSignXmlOutput {
    [JsonPropertyName("certificateNotAfter")] public required string CertificateNotAfter { get; init; }
}

public sealed record CryptoSignInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("algorithm")] public required string Algorithm { get; init; }
}

public sealed record CryptoSignOutput {
}

public sealed record CryptoVerifyInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("algorithm")] public required string Algorithm { get; init; }
    [JsonPropertyName("signature")] public required string Signature { get; init; }
}

public sealed record CryptoVerifyOutput {
    [JsonPropertyName("valid")] public required bool Valid { get; init; }
}

public sealed record CryptoCertificateInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("certificate")] public required string Certificate { get; init; }
}

public sealed record CryptoCertificateOutput {
    [JsonPropertyName("subject")] public required string Subject { get; init; }
    [JsonPropertyName("issuer")] public required string Issuer { get; init; }
    [JsonPropertyName("serialNumber")] public required string SerialNumber { get; init; }
    [JsonPropertyName("notBefore")] public required string NotBefore { get; init; }
    [JsonPropertyName("notAfter")] public required string NotAfter { get; init; }
}

public sealed record CryptoHashInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("algorithm")] public required string Algorithm { get; init; }
}

public sealed record CryptoHashOutput {
}

public sealed record CryptoHmacInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("secret")] public required string Secret { get; init; }
    [JsonPropertyName("algorithm")] public required string Algorithm { get; init; }
}

public sealed record CryptoHmacOutput {
}

public sealed record CryptoRandomInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("bytes")] public required long Bytes { get; init; }
}

public sealed record CryptoRandomOutput {
}

public sealed record RealtimePublishInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("room")] public required string Room { get; init; }
    [JsonPropertyName("event")] public required string Event { get; init; }
    [JsonPropertyName("data")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Data { get; init; }
}

public sealed record RealtimePublishOutput {
    [JsonPropertyName("delivered")] public required string Delivered { get; init; }
}

public sealed record RealtimePurgeCacheInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("tags")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Tags { get; init; }
    [JsonPropertyName("paths")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Paths { get; init; }
}

public sealed record RealtimePurgeCacheOutput {
    [JsonPropertyName("delivered")] public required string Delivered { get; init; }
    [JsonPropertyName("purged")] public required long Purged { get; init; }
}

public sealed record LogWriteInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("level")] public required string Level { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }
    [JsonPropertyName("fields")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Fields { get; init; }
}

public sealed record LogWriteOutput {
    [JsonPropertyName("accepted")] public required bool Accepted { get; init; }
    [JsonPropertyName("truncated")] public required bool Truncated { get; init; }
}

public sealed record AppCallCallInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("app")] public required string App { get; init; }
    [JsonPropertyName("export")] public required string Export { get; init; }
    [JsonPropertyName("payload")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Payload { get; init; }
}

public sealed record AppCallCallOutput {
    [JsonPropertyName("result")] public required JsonElement Result { get; init; }
}

public sealed record AppCallRegistryInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
}

public sealed record AppCallRegistryOutputAppsItem {
    [JsonPropertyName("app")] public required string App { get; init; }
    [JsonPropertyName("mount")] public required string Mount { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("menu")] public required JsonElement[] Menu { get; init; }
    [JsonPropertyName("permissions")] public required JsonElement[] Permissions { get; init; }
    [JsonPropertyName("tools")] public required JsonElement[] Tools { get; init; }
    [JsonPropertyName("untrusted")] public required bool Untrusted { get; init; }
}

public sealed record AppCallRegistryOutput {
    [JsonPropertyName("apps")] public required AppCallRegistryOutputAppsItem[] Apps { get; init; }
    [JsonPropertyName("untrusted")] public required bool Untrusted { get; init; }
    [JsonPropertyName("permissionsNote")] public required string PermissionsNote { get; init; }
    [JsonPropertyName("trustNote")] public required string TrustNote { get; init; }
}

public sealed record TelemetryCaptureErrorInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("level")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Level { get; init; }
    [JsonPropertyName("stack")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Stack { get; init; }
    [JsonPropertyName("fingerprint")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Fingerprint { get; init; }
    [JsonPropertyName("tags")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Tags { get; init; }
    [JsonPropertyName("extra")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Extra { get; init; }
}

public sealed record TelemetryCaptureErrorOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
}

public sealed record TelemetryEventInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("properties")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Properties { get; init; }
}

public sealed record TelemetryEventOutput {
}

public sealed record TelemetryMetricInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("value")] public required double Value { get; init; }
    [JsonPropertyName("tags")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Tags { get; init; }
}

public sealed record TelemetryMetricOutput {
}
