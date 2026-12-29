using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

public enum FunctionCodeLanguage
{
    [JsonStringEnumMemberName("javascript")] JavaScript,
    [JsonStringEnumMemberName("csharp")] CSharp,
}

public enum FunctionTriggerKind
{
    [JsonStringEnumMemberName("call")] Call,
    [JsonStringEnumMemberName("http")] Http,
    [JsonStringEnumMemberName("schedule")] Schedule,
    [JsonStringEnumMemberName("change")] Change,
    [JsonStringEnumMemberName("queue")] Queue,
    [JsonStringEnumMemberName("job")] Job,
    [JsonStringEnumMemberName("test")] Test,
}

public enum FunctionHealth
{
    [JsonStringEnumMemberName("healthy")] Healthy,
    [JsonStringEnumMemberName("failing")] Failing,
    [JsonStringEnumMemberName("paused")] Paused,
    [JsonStringEnumMemberName("never_run")] NeverRun,
}

public enum FunctionInvocationStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("user_error")] UserError,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("limit_exceeded")] LimitExceeded,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}

public enum FunctionBuildOrigin
{
    [JsonStringEnumMemberName("console")] Console,
    [JsonStringEnumMemberName("cli")] Cli,
}

public enum FunctionPartRole
{
    [JsonStringEnumMemberName("module")] Module,
    [JsonStringEnumMemberName("dependency")] Dependency,
    [JsonStringEnumMemberName("linemap")] LineMap,
    [JsonStringEnumMemberName("build_log")] BuildLog,
    [JsonStringEnumMemberName("other")] Other,
}

public enum FunctionVersionState
{
    [JsonStringEnumMemberName("preparing")] Preparing,
    [JsonStringEnumMemberName("ready")] Ready,
    [JsonStringEnumMemberName("rejected")] Rejected,
}

public enum FunctionHandlerAccess
{
    [JsonStringEnumMemberName("private")] Private,
    [JsonStringEnumMemberName("signed_in")] SignedIn,
    [JsonStringEnumMemberName("public")] Public,
    [JsonStringEnumMemberName("api_key")] ApiKey,
}

public enum FunctionGrantKind
{
    [JsonStringEnumMemberName("database")] Database,
    [JsonStringEnumMemberName("bucket")] Bucket,
    [JsonStringEnumMemberName("queue")] Queue,
    [JsonStringEnumMemberName("function")] Function,
}

public enum FunctionGrantAccess
{
    [JsonStringEnumMemberName("read")] Read,
    [JsonStringEnumMemberName("write")] Write,
    [JsonStringEnumMemberName("call")] Call,
}

public enum FunctionBuildSeverity
{
    [JsonStringEnumMemberName("error")] Error,
    [JsonStringEnumMemberName("warning")] Warning,
    [JsonStringEnumMemberName("info")] Info,
}

public enum FunctionLogLevel
{
    [JsonStringEnumMemberName("debug")] Debug,
    [JsonStringEnumMemberName("info")] Info,
    [JsonStringEnumMemberName("warn")] Warn,
    [JsonStringEnumMemberName("error")] Error,
}

public enum FunctionIssueStatus
{
    [JsonStringEnumMemberName("open")] Open,
    [JsonStringEnumMemberName("resolved")] Resolved,
}

public enum FunctionMetricsRange
{
    [JsonStringEnumMemberName("1h")] Hour,
    [JsonStringEnumMemberName("24h")] Day,
    [JsonStringEnumMemberName("7d")] Week,
    [JsonStringEnumMemberName("30d")] Month,
}

public sealed record FunctionVersionRef(string Id, int Number);

public sealed record FunctionHandlerRef(string Name, FunctionTriggerKind Trigger);

public sealed record FunctionProductionState(FunctionVersionRef? Version = null, DateTimeOffset? ActivatedAt = null);

public sealed record FunctionSummary(
    string Name,
    FunctionCodeLanguage Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<FunctionHandlerRef> Handlers,
    FunctionProductionState Production,
    FunctionHealth Health,
    long Invocations24h,
    long Errors24h,
    DateTimeOffset? DeletedAt = null);

public sealed record FunctionGrant(FunctionGrantKind Kind, string Name, FunctionGrantAccess Access);

public sealed record FunctionCandidate(FunctionVersionRef Version, int Percent, DateTimeOffset? HaltedAt = null, string? HaltReason = null);

public sealed record FunctionHandlerState(
    string Name,
    FunctionTriggerKind Trigger,
    bool Paused,
    FunctionHandlerAccess Access,
    DateTimeOffset? LastRunAt = null,
    FunctionInvocationStatus? LastStatus = null,
    DateTimeOffset? NextRunAt = null,
    long? LagMs = null,
    long? LagChanges = null,
    string? Url = null,
    string? CallName = null);

public sealed record FunctionEnvironmentState(
    string Environment,
    IReadOnlyList<FunctionHandlerState> Handlers,
    bool TriggersPaused,
    FunctionVersionRef? Active = null,
    FunctionCandidate? Candidate = null)
{
    public IReadOnlyList<string> MissingRegions { get; init => field = value ?? []; } = [];
}

public sealed record FunctionIssueCount(int Open);

public sealed record FunctionDetail(
    string Name,
    FunctionCodeLanguage Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<FunctionHandlerRef> Handlers,
    FunctionProductionState Production,
    FunctionHealth Health,
    long Invocations24h,
    long Errors24h,
    IReadOnlyList<FunctionGrant> Grants,
    IReadOnlyList<FunctionEnvironmentState> Environments,
    FunctionIssueCount Issues,
    string? Description = null,
    FunctionInvocationSummary? LastFailure = null,
    DateTimeOffset? DeletedAt = null)
{
    public IReadOnlyList<string> MissingRegions { get; init => field = value ?? []; } = [];
}

public sealed record FunctionActor(string Kind, string Id, string Label);

public sealed record FunctionSchemaMismatch(string Database, int BuiltAgainst, int Current);

public sealed record FunctionVersionSummary(
    string Id,
    int Number,
    FunctionVersionState State,
    DateTimeOffset CreatedAt,
    FunctionActor CreatedBy,
    FunctionCodeLanguage Language,
    long SizeBytes,
    FunctionBuildOrigin Origin,
    bool HasSources,
    IReadOnlyList<string> ActiveIn,
    IReadOnlyList<string> CandidateIn,
    string? Message = null,
    IReadOnlyList<FunctionSchemaMismatch>? SchemaMismatch = null);

public sealed record FunctionVersionPart(string Name, FunctionPartRole Role, long SizeBytes, string Sha256, string MediaType);

public sealed record FunctionBuildRecord(
    FunctionBuildOrigin Origin,
    IReadOnlyDictionary<string, string> Toolchain,
    string InputDigest,
    string OutputDigest,
    DateTimeOffset BuiltAt,
    string? CliVersion = null);

public sealed record FunctionVersionDetail(
    string Id,
    int Number,
    FunctionVersionState State,
    DateTimeOffset CreatedAt,
    FunctionActor CreatedBy,
    FunctionCodeLanguage Language,
    long SizeBytes,
    FunctionBuildOrigin Origin,
    bool HasSources,
    IReadOnlyList<string> ActiveIn,
    IReadOnlyList<string> CandidateIn,
    IReadOnlyList<FunctionBuildDiagnostic> Diagnostics,
    JsonElement Manifest,
    IReadOnlyList<FunctionVersionPart> Parts,
    FunctionBuildRecord Build,
    string? Message = null,
    IReadOnlyList<FunctionSchemaMismatch>? SchemaMismatch = null);

public sealed record FunctionBuildDiagnostic(FunctionBuildSeverity Severity, string Code, string Message, string? File = null, int? Line = null, int? Column = null);

public sealed record FunctionSourceEntry(string Path, string Text);

public sealed record FunctionSources(IReadOnlyList<FunctionSourceEntry> Files);

public sealed record FunctionInvocationSummary(
    string Id,
    string Function,
    string Handler,
    FunctionVersionRef Version,
    string Environment,
    FunctionTriggerKind Trigger,
    int Attempt,
    FunctionInvocationStatus Status,
    DateTimeOffset StartedAt,
    long WallMs,
    long CpuMs,
    long PeakMemoryBytes,
    int HostCalls,
    string? DeliveryId = null,
    string? ErrorMessage = null);

public sealed record FunctionLogEntry(
    DateTimeOffset At,
    FunctionLogLevel Level,
    string Message,
    JsonElement? Fields = null,
    string? File = null,
    int? Line = null);

public sealed record FunctionTimelineEntry(string Capability, string Target, string Outcome, long StartedAtMs, long DurationMs);

public sealed record FunctionErrorFrame(bool IsUserCode, string? Function = null, string? File = null, int? Line = null, int? Column = null);

public sealed record FunctionError(string Type, string Message, IReadOnlyList<FunctionErrorFrame> Frames);

public sealed record FunctionInvocationUsage(long ReadUnits, long WriteUnits, long EgressBytes);

public sealed record FunctionInvocationDetail(
    string Id,
    string Function,
    string Handler,
    FunctionVersionRef Version,
    string Environment,
    FunctionTriggerKind Trigger,
    int Attempt,
    FunctionInvocationStatus Status,
    DateTimeOffset StartedAt,
    long WallMs,
    long CpuMs,
    long PeakMemoryBytes,
    int HostCalls,
    JsonElement Event,
    bool Truncated,
    IReadOnlyList<FunctionLogEntry> Logs,
    IReadOnlyList<FunctionTimelineEntry> Timeline,
    FunctionInvocationUsage Usage,
    JsonElement? Output = null,
    FunctionError? Error = null,
    string? DeliveryId = null,
    string? ErrorMessage = null);

public sealed record FunctionBreakdownItem(string Key, long Invocations, long Errors);

public sealed record FunctionMetricsSeries(
    IReadOnlyList<IReadOnlyList<long>> Invocations,
    IReadOnlyList<IReadOnlyList<long>> Errors,
    IReadOnlyList<IReadOnlyList<long>> P50Ms,
    IReadOnlyList<IReadOnlyList<long>> P95Ms,
    IReadOnlyList<IReadOnlyList<long>> CpuMs);

public sealed record FunctionMetricsTotals(long Invocations, long Errors, long P95Ms, long DeadLetters);

public sealed record FunctionMetricsBreakdown(
    IReadOnlyList<FunctionBreakdownItem> Version,
    IReadOnlyList<FunctionBreakdownItem> Handler,
    IReadOnlyList<FunctionBreakdownItem> Trigger);

public sealed record FunctionMetrics(
    FunctionMetricsRange Range,
    long BucketMs,
    FunctionMetricsSeries Series,
    FunctionMetricsTotals Totals,
    FunctionMetricsBreakdown Breakdown)
{
    public IReadOnlyList<string> MissingRegions { get; init => field = value ?? []; } = [];
}

public sealed record FunctionTopFrame(string? Function = null, string? File = null, int? Line = null);

public sealed record FunctionIssue(
    string Id,
    string Type,
    string Message,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    long Count,
    IReadOnlyList<int> Versions,
    FunctionIssueStatus Status,
    FunctionTopFrame? TopFrame = null);

public sealed record FunctionScheduleState(string Cron, string TimeZone, string Overlap, string CatchUp, IReadOnlyList<DateTimeOffset> Next);

public sealed record FunctionChangeState(
    string Database,
    IReadOnlyList<string> Ops,
    string Consistency,
    string Mode,
    string OnFailure,
    string OnEpochChange,
    long LagMs,
    long LagChanges,
    string? Collection = null,
    IReadOnlyList<string>? WaitingFor = null,
    string? BlockedAt = null);

public sealed record FunctionQueueState(string Queue, int Concurrency, long LagMs);

public sealed record FunctionGapRange(string Origin, string FromHlc, string ToHlc);

public sealed record FunctionEnvironmentSettings(IReadOnlyDictionary<string, string> Databases);

public sealed record FunctionEnvironmentInfo(string Name, DateTimeOffset CreatedAt, FunctionEnvironmentSettings Settings, int Functions, int Secrets);

public sealed record FunctionSecret(
    string Name,
    string Environment,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    IReadOnlyList<string> UsedBy,
    DateTimeOffset? LastReadAt = null);

public sealed record FunctionTestResult(FunctionInvocationDetail Invocation, bool RolledBack);

public sealed record FunctionDeletedName(string Name, bool Deleted, string? Environment = null);
