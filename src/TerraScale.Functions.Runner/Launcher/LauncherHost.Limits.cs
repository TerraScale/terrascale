using TerraScale.Functions.Protocol;

namespace TerraScale.Functions.Runner.Launcher;

public sealed partial class LauncherHost
{
    private void RelieveMemoryPressure()
    {
        var working = Interlocked.Read(ref workingMemoryLimit);
        var limit = options.ContainerMemoryLimitBytes <= 0 ? working : working <= 0 ? options.ContainerMemoryLimitBytes : Math.Min(working, options.ContainerMemoryLimitBytes);
        if (limit <= 0)
        {
            return;
        }

        var living = runners.Values.Where(static runner => runner.State != RunnerState.Gone && runner.KilledFor is null).ToList();
        var total = living.Sum(static runner => runner.Resident);
        if (total <= (long)(limit * options.MemoryPressureShare))
        {
            return;
        }

        var victim = living.Where(static runner => runner.Active is null && runner.State != RunnerState.Starting).MaxBy(static runner => runner.Resident)
            ?? living.MaxBy(static runner => runner.Resident);
        if (victim is not null)
        {
            log($"launcher: runners use {total >> 20} MiB of the {limit >> 20} MiB memory limit; stopping runner {victim.Id} ({victim.Resident >> 20} MiB)");
            Kill(victim, KillReason.Pressure);
        }
    }

    private void Check(RunnerProcess runner, long now)
    {
        if (runner.State == RunnerState.Gone)
        {
            return;
        }

        if (runner.State == RunnerState.Starting && time.GetElapsedTime(runner.StartedAt, now) > options.StartTimeout + options.KillGrace)
        {
            Kill(runner, KillReason.Stopped);
            return;
        }

        var resident = ProcessClock.ResidentBytes(runner.Pid);
        var threads = ProcessClock.Threads(runner.Pid);
        if (resident < 0 || threads < 0)
        {
            Unmeasured(runner, "memory and threads");
            return;
        }

        if (threads > TerraScale.Sandbox.RunnerLimits.MaxThreads)
        {
            Kill(runner, KillReason.Threads);
            return;
        }

        runner.Resident = Math.Max(0, resident);
        runner.PeakResident = Math.Max(runner.PeakResident, resident);
        if (resident > options.RunnerResidentLimitBytes)
        {
            Kill(runner, KillReason.Memory);
            return;
        }

        if (runner.Active is { } active)
        {
            active.PeakResident = Math.Max(active.PeakResident, resident);
            var frozen = shares.FrozenFor(runner, active, now);
            if (frozen > CpuShares.MaxFrozen)
            {
                Kill(runner, KillReason.Deferred);
                return;
            }

            var wall = time.GetElapsedTime(active.StartedAt, now) - frozen;
            var threadNow = runner.Canary ? 0 : runner.Thread == 0 ? -1 : ProcessClock.ThreadCpuNanoseconds(runner.Pid, runner.Thread);
            var processNow = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
            if (threadNow < 0 || processNow < 0 || active.ProcessCpuStart < 0)
            {
                Unmeasured(runner, "CPU");
                return;
            }

            active.LastCpu = Math.Max(active.LastCpu, Math.Max(0, threadNow - active.CpuStart));
            var cpu = TimeSpan.FromTicks(active.LastCpu / 100);
            var processCpu = TimeSpan.FromTicks(Math.Max(0, processNow - active.ProcessCpuStart) / 100);
            var cpuLimit = (active.Cpu * 1.5) + options.KillGrace;
            if (wall > active.Wall + options.KillGrace)
            {
                Kill(runner, KillReason.WallClock);
            }
            else if (cpu > cpuLimit || processCpu > cpuLimit + options.BackgroundCpuAllowance)
            {
                Kill(runner, KillReason.Cpu);
            }
            else if (active.CancelledAt is { } cancelled && time.GetElapsedTime(cancelled, now) > options.CancelGrace)
            {
                Kill(runner, KillReason.Stopped);
            }

            return;
        }

        if (runner.State is RunnerState.Assigned or RunnerState.Spare && IdleCpuExceeded(runner, now))
        {
            Kill(runner, KillReason.IdleCpu);
            return;
        }

        if (runner.State == RunnerState.Spare)
        {
            var idleSpare = time.GetElapsedTime(runner.LastActivity, now);
            var anyAssigned = runners.Values.Any(static other => other.State == RunnerState.Assigned && other.KilledFor is null);
            if (!anyAssigned && idleSpare > options.IdleTimeout)
            {
                Kill(runner, KillReason.Idle);
            }

            return;
        }

        if (runner.State != RunnerState.Assigned)
        {
            return;
        }

        var idle = time.GetElapsedTime(runner.LastActivity, now);
        var age = time.GetElapsedTime(runner.StartedAt, now);
        if (idle > options.IdleTimeout)
        {
            Kill(runner, KillReason.Idle);
        }
        else if (runner.Invocations >= options.MaxInvocations || age > options.MaxLifetime)
        {
            Kill(runner, KillReason.Recycled);
        }
    }

    private void Unmeasured(RunnerProcess runner, string what)
    {
        if (runner.KilledFor is null)
        {
            log($"launcher: the {what} of runner {runner.Id} could not be read, so it is stopped");
            Kill(runner, KillReason.Unmeasured);
        }
    }

    private bool IdleCpuExceeded(RunnerProcess runner, long now)
    {
        var cpu = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        if (cpu < 0)
        {
            Unmeasured(runner, "idle CPU");
            return false;
        }

        if (runner.IdleCpuMark < 0 || time.GetElapsedTime(runner.IdleWindowStart, now) > options.IdleCpuWindow)
        {
            runner.IdleCpuMark = cpu;
            runner.IdleWindowStart = now;
            return false;
        }

        return TimeSpan.FromTicks((cpu - runner.IdleCpuMark) / 100) > options.IdleCpuAllowance;
    }

    private static (string Reason, string? KilledFor) Describe(KillReason? reason) => reason switch
    {
        null => ("exited", null),
        KillReason.Stopped => ("killed", null),
        KillReason.Memory => ("killed", RunnerKills.Name(RunnerKill.Memory)),
        KillReason.WallClock => ("killed", RunnerKills.Name(RunnerKill.WallClock)),
        KillReason.Cpu => ("killed", RunnerKills.Name(RunnerKill.Cpu)),
        KillReason.Idle => ("idle", null),
        KillReason.Recycled => ("recycled", null),
        KillReason.Pressure => ("pressure", null),
        KillReason.IdleCpu => ("killed", RunnerKills.Name(RunnerKill.IdleCpu)),
        KillReason.Deferred => ("deferred", RunnerKills.Name(RunnerKill.Deferred)),
        KillReason.Retired => ("retired", null),
        KillReason.Threads => ("killed", RunnerKills.Name(RunnerKill.Threads)),
        KillReason.Outbound => ("killed", null),
        KillReason.Unmeasured => ("unmeasured", null),
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    private async Task ReportFrozenAsync(RunnerProcess runner, long now, bool ahead, CancellationToken token)
    {
        if (runner.Active is not { } active || runner.State != RunnerState.Assigned)
        {
            return;
        }

        var frozen = (long)shares.FrozenFor(runner, active, now).TotalMilliseconds;
        var reported = Math.Min((long)CpuShares.MaxFrozen.TotalMilliseconds, ahead ? frozen + (long)(options.StatusInterval.TotalMilliseconds * 2) : frozen);
        if (reported <= active.FrozenReportedMilliseconds)
        {
            return;
        }

        active.FrozenReportedMilliseconds = reported;
        await SendAsync(Frame.Create(FrameKind.Measured, runner.Id, active.Id, new MeasuredMessage(active.LastCpu, active.PeakResident, null, reported)), token).ConfigureAwait(false);
    }
}
