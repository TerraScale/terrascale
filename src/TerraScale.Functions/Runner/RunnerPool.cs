using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

public interface IRunnerPool
{
    RunnerPoolHealth Health { get; }

    ValueTask<RunnerLease> AcquireAsync(string projectId, FunctionLanguage language, CancellationToken cancellationToken);

    void Release(RemoteRunner runner);

    IReadOnlyList<BusyRunner> Busy { get; }

    void Track(RemoteRunner runner, FunctionInvocation? invocation);

    ValueTask<bool> SetLimitsAsync(FunctionCpuLimits limits, CancellationToken cancellationToken);
}

public sealed record BusyRunner(uint Runner, string ProjectId, string InvocationId, bool Background);

public sealed record FunctionCpuLimits(long TotalCpuMilli, long PerRunnerCpuMilli, IReadOnlyList<uint> FrozenRunners, long MemoryLimitBytes = 0);

public sealed record RunnerShare(uint Runner, long ThrottledMilliseconds, bool Frozen);

public readonly union RunnerLease(RemoteRunner, RunnerUnavailable);

public sealed record RunnerUnavailable(string Code, string Reason, TimeSpan RetryAfter);

public sealed record RunnerPoolHealth(
    bool Enabled,
    bool Connected,
    string? Problem,
    int Runners,
    int Spares,
    long ResidentBytes,
    DateTimeOffset? LastStatusAt,
    CanaryReport? Canary)
{
    public bool Ready => Enabled && Connected && Problem is null && Canary is { Passed: true };

    public long TotalCpuMilli { get; init; }

    public long PerRunnerCpuMilli { get; init; }

    public long CpuCeilingMilli { get; init; }

    public long MemoryCeilingBytes { get; init; }

    public long CpuNanoseconds { get; init; }

    public IReadOnlyList<RunnerShare> Shares { get; init; } = [];

    public long RetiredRunners { get; init; }

    public string? LastRetireReason { get; init; }
}

public sealed record CanaryReport(bool Passed, long Generation, DateTimeOffset At, IReadOnlyList<CanaryFinding> Probes);

public sealed record CanaryFinding(string Probe, bool Blocked, string Detail);
