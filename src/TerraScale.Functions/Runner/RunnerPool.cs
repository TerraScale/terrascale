using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

public interface IRunnerPool
{
    RunnerPoolHealth Health { get; }

    ValueTask<RunnerLease> AcquireAsync(string projectId, FunctionLanguage language, CancellationToken cancellationToken);

    void Release(RemoteRunner runner);
}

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
}

public sealed record CanaryReport(bool Passed, long Generation, DateTimeOffset At, IReadOnlyList<CanaryFinding> Probes);

public sealed record CanaryFinding(string Probe, bool Blocked, string Detail);
