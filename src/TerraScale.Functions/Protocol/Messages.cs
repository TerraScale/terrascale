using System.Text.Json;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Protocol;

public sealed record HelloMessage(int Version, string Role, string Build, string? Isolation = null, bool TestEngine = false)
{
    public const string KernelIsolation = "kernel";
}

public sealed record SpawnMessage(FunctionLanguage Language);

public sealed record SpawnedMessage(bool Started, string? Problem, long StartMicroseconds, bool Unavailable = false);

public sealed record ExitedMessage(string Reason, string? KilledFor, int? ExitCode, long CpuNanoseconds, long PeakResidentBytes);

public sealed record ReadyMessage(int Pid, int InvocationThread, string Sandbox, string? Problem, IReadOnlyList<FunctionLanguage> Languages);

public sealed record LoadMessage(string Sha256, FunctionLanguage Language, IReadOnlyList<PartWire> Parts, IReadOnlyList<string>? VerifiedPackageSha256 = null);

public sealed record PartWire(string Name, FunctionArtifactRole Role, int Bytes, string Sha256);

public sealed record PrepareMessage(string Sha256, string ProjectId, BudgetWire Budget, IReadOnlyList<string>? VerifiedPackageSha256 = null);

public sealed record PreparedMessage(string Kind, IReadOnlyList<string>? Exports, IReadOnlyList<DiagnosticWire>? Diagnostics, long RetryAfterMilliseconds, long ApproximateBytes, bool Retiring = false);

public sealed record RunMessage(string Sha256, InvocationWire Invocation, BudgetWire Budget);

public sealed record HostCallMessage(long Call, string Op, bool Synchronous);

public sealed record HostReplyMessage(long Call, bool Answered, bool LimitExceeded, string? Kind, string? Message);

public sealed record LogMessage(long AtMilliseconds, string Level, string Message, LocationWire? Location);

public sealed record DoneMessage(OutcomeWire Outcome, bool Retiring = false);

public sealed record CancelMessage(string Reason);

public sealed record MeasuredMessage(long CpuNanoseconds, long PeakResidentBytes, string? KilledFor, long FrozenMilliseconds = 0);

public sealed record CanaryMessage(IReadOnlyList<string> DataFiles, IReadOnlyList<int> ServerPids, IReadOnlyList<string> Addresses);

public sealed record CanaryResultMessage(IReadOnlyList<CanaryProbe> Probes, bool Passed);

public sealed record CanaryProbe(string Probe, bool Blocked, string Detail);

public sealed record StatusMessage(
    int Runners,
    int Spares,
    long ResidentBytes,
    string? Problem,
    long TotalCpuMilli = 0,
    long PerRunnerCpuMilli = 0,
    IReadOnlyList<RunnerShareWire>? Shares = null,
    long CpuCeilingMilli = 0,
    long MemoryCeilingBytes = 0,
    long CpuNanoseconds = 0);

public sealed record RunnerShareWire(uint Runner, long ThrottledMilliseconds, bool Frozen);

public sealed record StopMessage(string Reason);

public sealed record RetiringMessage(string Reason);

public sealed record LimitsMessage(long TotalCpuMilli, long PerRunnerCpuMilli, IReadOnlyList<uint> FrozenRunners, long MemoryLimitBytes = 0);

public sealed record BudgetWire(
    long WallClockMilliseconds,
    long CpuMilliseconds,
    long MemoryBytes,
    long MaxStackBytes,
    long MaxResponseBytes,
    int MaxHostCalls,
    int MaxConcurrentHostCalls,
    int MaxLogLines,
    int MaxLogLineBytes,
    long PrepareTimeMilliseconds);

public sealed record InvocationWire(
    string InvocationId,
    string ProjectId,
    string FunctionName,
    string VersionId,
    string Export,
    int Attempt,
    int CallDepth,
    DateTimeOffset StartedAt,
    JsonElement Event,
    IReadOnlyDictionary<string, string> Settings);

public sealed record LocationWire(string File, int Line, int Column);

public sealed record DiagnosticWire(FunctionDiagnosticSeverity Severity, string Code, string Message, LocationWire? Location);

public sealed record StackFrameWire(string? Function, LocationWire? Location, bool IsUserCode);

public sealed record OutcomeWire(
    string Kind,
    string? Name = null,
    string? Code = null,
    string? Message = null,
    int Status = 0,
    long Limit = 0,
    long Observed = 0,
    IReadOnlyList<StackFrameWire>? Stack = null,
    IReadOnlyList<KeyValuePair<string, string>>? Headers = null,
    bool HasHttp = false,
    int BodyOffset = 0,
    long RetryAfterMilliseconds = 0,
    int HostCalls = 0,
    long LogBytes = 0,
    long? PeakMemoryBytes = null);
