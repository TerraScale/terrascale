using System.Net.Sockets;
using System.Threading.Channels;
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
    public long ProcessCpuStart { get; init; }

    public long Id { get; } = id;

    public FrameKind Kind { get; } = kind;

    public TimeSpan Wall { get; } = wall;

    public TimeSpan Cpu { get; } = cpu;

    public long CpuStart { get; } = cpuStart;

    public long StartedAt { get; } = startedAt;

    public long PeakResident { get; set; }

    public long LastCpu { get; set; }

    public long? CancelledAt { get; set; }

    public long FrozenNanoseconds { get; set; }

    public long FrozenReportedMilliseconds { get; set; }
}

internal sealed class RunnerProcess(uint id, FunctionLanguage language, int pid, int socket, int errorPipe, int pidfd, long startedAt) : IDisposable
{
    public const int OutboundFrames = 64;

    private const int ErrorTailBytes = 4096;
    private readonly Lock signalGate = new();
    private readonly Channel<Frame> outbound = System.Threading.Channels.Channel.CreateBounded<Frame>(new BoundedChannelOptions(OutboundFrames) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private bool released;
    private readonly Lock errorGate = new();
    private readonly byte[] errorTail = new byte[ErrorTailBytes];
    private int errorLength;
    private Task? errorReader;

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

    public long IdleCpuMark { get; set; } = -1;

    public long IdleWindowStart { get; set; }

    public ActiveWork? Active { get; set; }

    public KillReason? KilledFor { get; set; }

    public bool Frozen { get; set; }

    public long FrozenAt { get; set; }

    public bool Throttled { get; set; }

    public long ThrottledAt { get; set; }

    public long ThrottledNanoseconds { get; set; }

    public long PeriodCpuStart { get; set; } = -1;

    public long PeriodCpu { get; set; }

    public bool Retiring { get; set; }

    public long LastProcessCpu { get; set; }

    public long Generation { get; init; }

    public int Uid { get; init; }

    public bool Canary { get; init; }

    public long CanaryRequest { get; init; }

    public void StartErrorReader() => errorReader ??= Task.Run(ReadErrorsAsync);

    public async Task<string> ErrorTailAsync(TimeSpan wait)
    {
        if (errorReader is { } reader)
        {
            try
            {
                await reader.WaitAsync(wait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        lock (errorGate)
        {
            return System.Text.Encoding.UTF8.GetString(errorTail, 0, errorLength);
        }
    }

    public bool Post(Frame frame) => outbound.Writer.TryWrite(frame);

    public void StartWriter(Action<RunnerProcess> failed) => _ = Task.Run(async () =>
    {
        await foreach (var frame in outbound.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (!await Channel.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false))
            {
                failed(this);
                return;
            }
        }
    });

    public int Signal(int signal)
    {
        lock (signalGate)
        {
            return released ? 0 : PosixSpawn.Send(Pid, pidfd, signal);
        }
    }

    public void Dispose()
    {
        _ = outbound.Writer.TryComplete();
        lock (signalGate)
        {
            if (!released)
            {
                released = true;
                PosixSpawn.Release(pidfd);
            }
        }

        Channel.Dispose();
    }

    private async Task ReadErrorsAsync()
    {
        using var stream = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(errorPipe, true), FileAccess.Read, 1, true);
        var buffer = new byte[ErrorTailBytes];
        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return;
            }

            if (read == 0)
            {
                return;
            }

            lock (errorGate)
            {
                var keep = Math.Min(errorLength, ErrorTailBytes - read);
                Buffer.BlockCopy(errorTail, errorLength - keep, errorTail, 0, keep);
                Buffer.BlockCopy(buffer, 0, errorTail, keep, read);
                errorLength = keep + read;
            }
        }
    }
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
    IdleCpu,
    Deferred,
    Retired,
    Threads,
    Outbound,
    Unmeasured,
}
