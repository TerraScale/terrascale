using System.Text.Json;

namespace TerraScale;

public sealed record CreateFunctionRequest(string Name, FunctionCodeLanguage Language);

public sealed record UpdateFunctionRequest(IReadOnlyList<FunctionGrant>? Grants = null, string? Description = null);

public sealed record ActivateFunctionVersionRequest(string Version, string? Reason = null);

public sealed record FunctionCandidateRequest(string Version, int Percent);

public sealed record FunctionTriggerPause(string Id, bool Paused);

public sealed record UpdateFunctionEnvironmentRequest(
    FunctionCandidateRequest? Candidate = null,
    bool? EndCandidate = null,
    bool? TriggersPaused = null,
    IReadOnlyList<FunctionTriggerPause>? Triggers = null,
    FunctionEnvironmentSettings? Settings = null);

public sealed record TestFunctionRequest(JsonElement Event, bool DryRun = true, string? Environment = null, string? Version = null);

public sealed record CreateFunctionEnvironmentRequest(string Name);

public sealed record UpdateFunctionEnvironmentSettingsRequest(FunctionEnvironmentSettings Settings);

public sealed record PutFunctionSecretRequest(string Value);

public sealed record FunctionUploadPart(string Name, FunctionPartRole Role, ReadOnlyMemory<byte> Bytes, string MediaType);

public sealed record FunctionVersionUpload(
    ReadOnlyMemory<byte> Manifest,
    IReadOnlyList<FunctionUploadPart> Build,
    ReadOnlyMemory<byte>? Sources = null,
    string? Message = null);

public sealed record FunctionInvocationFilter(
    FunctionInvocationStatus? Status = null,
    FunctionTriggerKind? Trigger = null,
    string? Handler = null,
    int? Version = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null);

public sealed record FunctionListFilter(FunctionHealth? Health = null, FunctionTriggerKind? Trigger = null, string? Query = null, bool IncludeDeleted = false, string? Database = null);
