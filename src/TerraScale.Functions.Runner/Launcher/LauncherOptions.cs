using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner.Launcher;

public sealed record LauncherOptions(
    string SocketPath,
    string RunnerPath,
    string ScratchRoot,
    IReadOnlyList<FunctionLanguage> Languages)
{
    public int SparesPerLanguage { get; init; } = 1;

    public int MaxRunners { get; init; } = 24;

    public long RunnerResidentLimitBytes { get; init; } = 160L * 1024 * 1024;

    public long RunnerHeapLimitBytes { get; init; } = 96L * 1024 * 1024;

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan MaxLifetime { get; init; } = TimeSpan.FromHours(1);

    public int MaxInvocations { get; init; } = 10_000;

    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan KillGrace { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromSeconds(1);

    public string? DotnetRoot { get; init; }

    public bool RoundTripEngine { get; init; }

    public LauncherIsolation Isolation { get; init; } = LauncherIsolation.Gvisor;

    public int FirstRunnerUid { get; init; }

    public int RunnerUidCount { get; init; }

    public long ContainerMemoryLimitBytes { get; init; }

    public double MemoryPressureShare { get; init; } = 0.85;

    public long ContainerCpuMilli { get; init; }

    public TimeSpan BackgroundCpuAllowance { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan IdleCpuWindow { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan IdleCpuAllowance { get; init; } = TimeSpan.FromMilliseconds(500);
}

public enum LauncherIsolation
{
    Gvisor,
    Runc,
}
