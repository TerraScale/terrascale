using System.Text.Json;

namespace TerraScale.Server.Features.Functions;

public sealed record WireList<T>(IReadOnlyList<T> Items, string? NextCursor = null, IReadOnlyList<string>? MissingRegions = null);

public sealed record VersionRef(string Id, int Number);

public sealed record HandlerSummary(string Name, string Trigger);

public sealed record ProductionState(VersionRef? Version, DateTimeOffset? ActivatedAt);

public sealed record FunctionSummary(
    string Name,
    string Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<HandlerSummary> Handlers,
    ProductionState Production,
    string Health,
    long Invocations24h,
    long Errors24h,
    DateTimeOffset? DeletedAt);

public sealed record IssueCount(int Open);

public sealed record FunctionDetail(
    string Name,
    string Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<HandlerSummary> Handlers,
    ProductionState Production,
    string Health,
    long Invocations24h,
    long Errors24h,
    DateTimeOffset? DeletedAt,
    string? Description,
    IReadOnlyList<GrantRecord> Grants,
    IReadOnlyList<EnvironmentState> Environments,
    IssueCount Issues,
    InvocationSummary? LastFailure,
    IReadOnlyList<string> MissingRegions);

public sealed record CandidateState(VersionRef Version, int Percent, DateTimeOffset? HaltedAt, string? HaltReason);

public sealed record HandlerState(
    string Name,
    string Trigger,
    DateTimeOffset? LastRunAt,
    string? LastStatus,
    DateTimeOffset? NextRunAt,
    long? LagMs,
    long? LagChanges,
    string? Url,
    string? CallName,
    bool Paused,
    string Access);

public sealed record EnvironmentState(
    string Environment,
    VersionRef? Active,
    CandidateState? Candidate,
    IReadOnlyList<HandlerState> Handlers,
    bool TriggersPaused,
    IReadOnlyList<string>? MissingRegions = null);

public sealed record SchemaMismatch(string Database, string BuiltAgainst, string Current);

public sealed record VersionSummary(
    string Id,
    int Number,
    string State,
    DateTimeOffset CreatedAt,
    CreatorRecord CreatedBy,
    string? Message,
    string Language,
    long SizeBytes,
    string Origin,
    bool HasSources,
    IReadOnlyList<string> ActiveIn,
    IReadOnlyList<string> CandidateIn,
    IReadOnlyList<SchemaMismatch>? SchemaMismatch);

public sealed record VersionDetail(
    string Id,
    int Number,
    string State,
    DateTimeOffset CreatedAt,
    CreatorRecord CreatedBy,
    string? Message,
    string Language,
    long SizeBytes,
    string Origin,
    bool HasSources,
    IReadOnlyList<string> ActiveIn,
    IReadOnlyList<string> CandidateIn,
    IReadOnlyList<SchemaMismatch>? SchemaMismatch,
    IReadOnlyList<DiagnosticRecord> Diagnostics,
    JsonElement Manifest,
    IReadOnlyList<PartRecord> Parts,
    BuildRecordInfo Build);

public sealed record SourceFileEntry(string Path, string Text);

public sealed record SourceFiles(IReadOnlyList<SourceFileEntry> Files);

public sealed record LogLine(DateTimeOffset At, string Level, string Message, JsonElement? Fields, string? File, int? Line);

public sealed record TimelineEntry(string Capability, string Target, string Outcome, long StartedAtMs, long DurationMs);

public sealed record ErrorFrame(string? Function, string? File, int? Line, int? Column, bool IsUserCode);

public sealed record InvocationError(string Type, string Message, IReadOnlyList<ErrorFrame> Frames);

public sealed record InvocationUsage(long ReadUnits, long WriteUnits, long EgressBytes);

public sealed record InvocationSummary(
    string Id,
    string Function,
    string Handler,
    VersionRef Version,
    string Environment,
    string Trigger,
    string? DeliveryId,
    int Attempt,
    string Status,
    DateTimeOffset StartedAt,
    long WallMs,
    long CpuMs,
    long PeakMemoryBytes,
    int HostCalls,
    string? ErrorMessage);

public sealed record InvocationDetail(
    string Id,
    string Function,
    string Handler,
    VersionRef Version,
    string Environment,
    string Trigger,
    string? DeliveryId,
    int Attempt,
    string Status,
    DateTimeOffset StartedAt,
    long WallMs,
    long CpuMs,
    long PeakMemoryBytes,
    int HostCalls,
    string? ErrorMessage,
    JsonElement Event,
    JsonElement? Output,
    bool Truncated,
    IReadOnlyList<LogLine> Logs,
    IReadOnlyList<TimelineEntry> Timeline,
    InvocationError? Error,
    InvocationUsage Usage);

public sealed record TestResult(InvocationDetail Invocation, bool RolledBack);

public sealed record MetricSeries(
    IReadOnlyList<long[]> Invocations,
    IReadOnlyList<long[]> Errors,
    IReadOnlyList<long[]> P50Ms,
    IReadOnlyList<long[]> P95Ms,
    IReadOnlyList<long[]> CpuMs);

public sealed record MetricTotals(long Invocations, long Errors, long P95Ms, long DeadLetters);

public sealed record MetricBreakdownItem(string Key, long Invocations, long Errors);

public sealed record MetricBreakdown(IReadOnlyList<MetricBreakdownItem> Version, IReadOnlyList<MetricBreakdownItem> Handler, IReadOnlyList<MetricBreakdownItem> Trigger);

public sealed record FunctionMetrics(string Range, long BucketMs, MetricSeries Series, MetricTotals Totals, MetricBreakdown Breakdown, IReadOnlyList<string> MissingRegions);

public sealed record IssueFrame(string? Function, string? File, int? Line);

public sealed record FunctionIssue(
    string Id,
    string Type,
    string Message,
    IssueFrame? TopFrame,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    long Count,
    IReadOnlyList<int> Versions,
    string Status);

public sealed record EnvironmentSettings(IReadOnlyDictionary<string, string> Databases, IReadOnlyDictionary<string, string>? Values, bool? AllowInsecureHttp);

public sealed record EnvironmentInfo(string Name, DateTimeOffset CreatedAt, EnvironmentSettings Settings, int Functions, int Secrets);

public sealed record SecretInfo(string Name, string Environment, DateTimeOffset UpdatedAt, CreatorRecord UpdatedBy, IReadOnlyList<string> UsedBy, DateTimeOffset? LastReadAt);

public sealed record SecretDeleted(string Name, string Environment, bool Deleted);

public sealed record EnvironmentDeleted(string Name, bool Deleted);

public sealed record CreateFunctionRequest(string? Name, string? Language, string? Description);

public sealed record PatchFunctionRequest(IReadOnlyList<GrantRecord>? Grants, string? Description);

public sealed record ActivateRequest(string? Version, string? Reason);

public sealed record CandidatePatch(string? Version, int? Percent);

public sealed record TriggerPause(string Id, bool Paused);

public sealed record EnvironmentPatchRequest(CandidatePatch? Candidate, bool? EndCandidate, bool? TriggersPaused, IReadOnlyList<TriggerPause>? Triggers, EnvironmentSettings? Settings);

public sealed record CreateEnvironmentRequest(string? Name);

public sealed record PatchEnvironmentRequest(EnvironmentSettings? Settings);

public sealed record PutSecretRequest(string? Value);

public sealed record TestRequest(JsonElement? Event, string? Environment, bool? DryRun, string? Version);
