namespace TerraScale.Functions.Runtime;

public readonly union FunctionRunOutcome(FunctionCompleted, FunctionRejected, FunctionFailed, FunctionBusy, FunctionUnavailable);

public sealed record FunctionUnavailable(string Code, string Reason, TimeSpan RetryAfter);

public sealed record FunctionRejected(string Code, string Message, int Status, FunctionUsage Usage, IReadOnlyList<FunctionLogLine> Logs);

public sealed record FunctionCompleted(ReadOnlyMemory<byte> ResultJson, FunctionHttpResult? Http, FunctionUsage Usage, IReadOnlyList<FunctionLogLine> Logs);

public sealed record FunctionHttpResult(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, ReadOnlyMemory<byte> Body);

public sealed record FunctionFailed(FunctionFailure Failure, FunctionUsage Usage, IReadOnlyList<FunctionLogLine> Logs);

public readonly union FunctionFailure(UserCodeError, LimitExceeded, HostCallFailed, EngineFault, Cancelled);

public sealed record UserCodeError(string Name, string Message, IReadOnlyList<FunctionStackFrame> Stack);

public sealed record LimitExceeded(string Kind, long Limit, long Observed);

public sealed record HostCallFailed(string Capability, string Code, string Message);

public sealed record EngineFault(string Message)
{
    public bool OutcomeUnknown { get; init; }

    public bool EscapeAttempt { get; init; }
}

public sealed record Cancelled(string Reason)
{
    public const string Deferred = "deferred";

    public bool IsDeferred => string.Equals(Reason, Deferred, StringComparison.Ordinal);
}

public sealed record FunctionStackFrame(string? Function, FunctionSourceLocation? Location, bool IsUserCode);

public sealed record FunctionUsage(
    TimeSpan Wall,
    TimeSpan Cpu,
    long? PeakMemoryBytes,
    int HostCalls,
    long ReadUnits,
    long WriteUnits,
    long EgressBytes,
    long LogBytes)
{
    public static FunctionUsage None { get; } = new(TimeSpan.Zero, TimeSpan.Zero, null, 0, 0, 0, 0, 0);
}

public sealed record FunctionLogLine(DateTimeOffset At, string Level, string Message, FunctionSourceLocation? Location);
