using System.Net.Sockets;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner.Launcher;

internal enum RunnerState
{
    Starting,
    Spare,
    Assigned,
    Gone,
}

internal sealed class ActiveWork(long id, FrameKind kind, TimeSpan wall, TimeSpan cpu, long cpuStart, long startedAt)
{
    public long Id { get; } = id;

    public FrameKind Kind { get; } = kind;

    public TimeSpan Wall { get; } = wall;

    public TimeSpan Cpu { get; } = cpu;

    public long CpuStart { get; } = cpuStart;

    public long StartedAt { get; } = startedAt;

    public long PeakResident { get; set; }

    public long LastCpu { get; set; }

    public long? CancelledAt { get; set; }
}

internal sealed class RunnerProcess(uint id, FunctionLanguage language, int pid, int socket, long startedAt) : IDisposable
{
    public uint Id { get; } = id;

    public FunctionLanguage Language { get; } = language;

    public int Pid { get; } = pid;

    public long StartedAt { get; } = startedAt;

    public FrameChannel Channel { get; } = new(new NetworkStream(new Socket(new SafeSocketHandle(socket, true)), true));

    public TaskCompletionSource<ReadyMessage?> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RunnerState State { get; set; } = RunnerState.Starting;

    public int Thread { get; set; }

    public long LastActivity { get; set; } = startedAt;

    public int Invocations { get; set; }

    public long CpuTotal { get; set; }

    public long PeakResident { get; set; }

    public long Resident { get; set; }

    public ActiveWork? Active { get; set; }

    public KillReason? KilledFor { get; set; }

    public int Uid { get; init; }

    public bool Canary { get; init; }

    public long CanaryRequest { get; init; }

    public void Dispose() => Channel.Dispose();
}

internal enum KillReason
{
    Stopped,
    Memory,
    WallClock,
    Cpu,
    Idle,
    Recycled,
    Pressure,
}
