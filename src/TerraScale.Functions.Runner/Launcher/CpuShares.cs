using System.Globalization;
using TerraScale.Functions.Protocol;

namespace TerraScale.Functions.Runner.Launcher;

internal sealed class CpuShares
{
    public static readonly TimeSpan Period = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaxFrozen = TimeSpan.FromSeconds(60);
    private const long NanosecondsPerMilliCore = 100_000;
    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly Action<RunnerProcess, string, int> refused;
    private HashSet<uint> frozen = [];
    private long periodStart;

    public CpuShares(TimeProvider time, long containerCpuMilli, Action<RunnerProcess, string, int> refused)
    {
        this.time = time;
        this.refused = refused;
        periodStart = time.GetTimestamp();
        CeilingMilli = Math.Max(1, containerCpuMilli);
        TotalCpuMilli = CeilingMilli;
        PerRunnerCpuMilli = Math.Max(1, TotalCpuMilli / 4);
    }

    public long CeilingMilli { get; }

    public long TotalCpuMilli { get; private set; }

    public long PerRunnerCpuMilli { get; private set; }

    public static long ContainerCeilingMilli()
    {
        try
        {
            var fields = File.ReadAllText("/sys/fs/cgroup/cpu.max").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length == 2
                && long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota)
                && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period)
                && quota > 0 && period > 0)
            {
                return Math.Max(1, quota * 1000 / period);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return Environment.ProcessorCount * 1000L;
    }

    public TimeSpan FrozenFor(RunnerProcess runner, ActiveWork active, long now)
    {
        var frozenNanoseconds = active.FrozenNanoseconds;
        if (runner.Frozen)
        {
            frozenNanoseconds += (long)time.GetElapsedTime(Math.Max(runner.FrozenAt, active.StartedAt), now).TotalNanoseconds;
        }

        return TimeSpan.FromTicks(frozenNanoseconds / 100);
    }

    public IReadOnlyList<RunnerProcess> Apply(LimitsMessage limits, IEnumerable<RunnerProcess> runners)
    {
        var thawed = new List<RunnerProcess>();
        lock (gate)
        {
            TotalCpuMilli = Math.Clamp(limits.TotalCpuMilli, 1, CeilingMilli);
            PerRunnerCpuMilli = Math.Clamp(limits.PerRunnerCpuMilli, 1, TotalCpuMilli);
            frozen = [.. limits.FrozenRunners ?? []];
            var now = time.GetTimestamp();
            foreach (var runner in runners)
            {
                if (runner.State == RunnerState.Gone)
                {
                    continue;
                }

                var wanted = frozen.Contains(runner.Id);
                if (wanted && !runner.Frozen)
                {
                    runner.Frozen = true;
                    runner.FrozenAt = now;
                    Signal(runner, "freeze", runner.Signal(PosixSpawn.SignalStop));
                }
                else if (!wanted && runner.Frozen)
                {
                    if (runner.Active is { } active)
                    {
                        active.FrozenNanoseconds = FrozenFor(runner, active, now).Ticks * 100;
                        thawed.Add(runner);
                    }

                    runner.Frozen = false;
                    if (!runner.Throttled)
                    {
                        Signal(runner, "continue", runner.Signal(PosixSpawn.SignalContinue));
                    }
                }
            }
        }

        return thawed;
    }

    public void Tick(IEnumerable<RunnerProcess> runners, long now)
    {
        lock (gate)
        {
            var living = runners.Where(static runner => runner.State != RunnerState.Gone && runner.KilledFor is null && !runner.Canary).ToList();
            if (time.GetElapsedTime(periodStart, now) >= Period)
            {
                periodStart = now;
                foreach (var runner in living)
                {
                    if (runner.Throttled)
                    {
                        runner.Throttled = false;
                        runner.ThrottledNanoseconds += (long)time.GetElapsedTime(runner.ThrottledAt, now).TotalNanoseconds;
                        if (!runner.Frozen)
                        {
                            Signal(runner, "continue", runner.Signal(PosixSpawn.SignalContinue));
                        }
                    }

                    runner.PeriodCpuStart = ProcessClock.ProcessTickNanoseconds(runner.Pid);
                    runner.LastProcessCpu = Math.Max(runner.LastProcessCpu, runner.PeriodCpuStart);
                    runner.PeriodCpu = 0;
                }

                return;
            }

            var perRunner = PerRunnerCpuMilli * NanosecondsPerMilliCore;
            var total = TotalCpuMilli * NanosecondsPerMilliCore;
            var used = 0L;
            foreach (var runner in living)
            {
                if (!runner.Throttled && !runner.Frozen && runner.PeriodCpuStart >= 0 && ProcessClock.ProcessTickNanoseconds(runner.Pid) is var cpu and >= 0)
                {
                    runner.PeriodCpu = Math.Max(0, cpu - runner.PeriodCpuStart);
                    runner.LastProcessCpu = Math.Max(runner.LastProcessCpu, cpu);
                }

                used += runner.PeriodCpu;
                if (runner.State == RunnerState.Assigned && runner.PeriodCpu >= perRunner)
                {
                    Throttle(runner, now);
                }
            }

            if (used < total)
            {
                return;
            }

            foreach (var runner in living.Where(static runner => runner.PeriodCpu > 0))
            {
                Throttle(runner, now);
            }
        }
    }

    public IReadOnlyList<RunnerShareWire> Report(IEnumerable<RunnerProcess> runners, long now)
    {
        lock (gate)
        {
            return
            [
                .. runners
                    .Where(static runner => runner.State != RunnerState.Gone && (runner.Frozen || runner.Throttled || runner.ThrottledNanoseconds > 0))
                    .Select(runner => new RunnerShareWire(
                        runner.Id,
                        (runner.ThrottledNanoseconds + (runner.Throttled ? (long)time.GetElapsedTime(runner.ThrottledAt, now).TotalNanoseconds : 0)) / 1_000_000,
                        runner.Frozen)),
            ];
        }
    }

    private void Throttle(RunnerProcess runner, long now)
    {
        if (runner.Throttled || runner.Frozen)
        {
            return;
        }

        runner.Throttled = true;
        runner.ThrottledAt = now;
        Signal(runner, "throttle", runner.Signal(PosixSpawn.SignalStop));
    }

    private void Signal(RunnerProcess runner, string action, int error)
    {
        if (error != 0)
        {
            refused(runner, action, error);
        }
    }
}
