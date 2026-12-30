using System.Text.Json;

namespace TerraScale.Server.Features.Functions;

public sealed record GrantRecord(string Kind, string Name, string Access);

public sealed record CreatorRecord(string Kind, string Id, string Label);

public sealed record FunctionRecord(
    string ProjectId,
    string Name,
    string Language,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeletedAt,
    int LastVersion,
    IReadOnlyList<GrantRecord> Grants);

public sealed record PartRecord(string Name, string Role, long SizeBytes, string Sha256, string MediaType);

public sealed record DiagnosticRecord(string Severity, string Code, string Message, string? File = null, int? Line = null, int? Column = null);

public sealed record BuildRecordInfo(
    string Origin,
    IReadOnlyDictionary<string, string> Toolchain,
    string InputDigest,
    string OutputDigest,
    DateTimeOffset BuiltAt,
    string? CliVersion);

public sealed record HandlerRecord(
    string Name,
    string Trigger,
    string Access,
    string? Path,
    IReadOnlyList<string>? Methods,
    string? Queue = null,
    int? Concurrency = null,
    int? BatchSize = null,
    string? Cron = null,
    string? TimeZone = null,
    string? Overlap = null,
    string? CatchUp = null);

public sealed record VersionRecord(
    string Id,
    string ProjectId,
    string Function,
    int Number,
    string State,
    string Language,
    DateTimeOffset CreatedAt,
    CreatorRecord CreatedBy,
    string? Message,
    long SizeBytes,
    string Origin,
    bool HasSources,
    JsonElement Manifest,
    IReadOnlyList<PartRecord> Parts,
    BuildRecordInfo Build,
    IReadOnlyList<DiagnosticRecord> Diagnostics,
    IReadOnlyList<HandlerRecord> Handlers,
    IReadOnlyList<string> Secrets,
    string ArtifactSha256,
    string? SourcesSha256,
    long SourcesBytes,
    DateTimeOffset? RetryAt,
    int CheckAttempts,
    bool ChecksPassed = false,
    IReadOnlyList<PrepareAttemptRecord>? PrepareUnavailable = null);

public sealed record PrepareAttemptRecord(string Code, string Reason);

public sealed record EnvironmentRecord(
    string ProjectId,
    string Name,
    DateTimeOffset CreatedAt,
    IReadOnlyDictionary<string, string> Databases,
    IReadOnlyDictionary<string, string> Settings,
    bool AllowInsecureHttp);

public sealed record CandidateRecord(string VersionId, int Number, int Percent, DateTimeOffset StartedAt, DateTimeOffset? HaltedAt, string? HaltReason);

public sealed record DeploymentRecord(
    string ProjectId,
    string Function,
    string Environment,
    string? ActiveVersionId,
    int ActiveNumber,
    DateTimeOffset? ActivatedAt,
    CandidateRecord? Candidate,
    bool TriggersPaused,
    IReadOnlyList<string> PausedTriggers,
    DateTimeOffset UpdatedAt);

public sealed record ActivationRecord(
    string Id,
    string ProjectId,
    string Function,
    string Environment,
    string Kind,
    string? VersionId,
    int Number,
    int? Percent,
    string? Reason,
    CreatorRecord By,
    DateTimeOffset At);

public sealed record SecretRecord(
    string ProjectId,
    string Environment,
    string Name,
    string Sealed,
    DateTimeOffset UpdatedAt,
    CreatorRecord UpdatedBy,
    DateTimeOffset? LastReadAt);

public sealed record IdempotencyRecordInfo(
    string ProjectId,
    string Key,
    string Fingerprint,
    int Status,
    string? Body,
    string Summary,
    IReadOnlyDictionary<string, string> Headers,
    DateTimeOffset CreatedAt,
    DateTimeOffset BodyUntil,
    DateTimeOffset ExpiresAt,
    string? RunningToken = null,
    string? Server = null);
