using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

public sealed record RunnerPoolOptions
{
    public int MaxRunnersPerProject { get; init; } = 8;

    public TimeSpan SpawnTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan LeaseWait { get; init; } = TimeSpan.FromSeconds(2);

    public int ModulesPerRunner { get; init; } = 16;
}

public sealed class LocalRunnerPool(LauncherLink link, RunnerPoolOptions options, TimeProvider time) : IRunnerPool, IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string Project, FunctionLanguage Language), ProjectRunners> projects = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, BusyRunner> busy = new();

    public RunnerPoolOptions Options => options;

    public CanaryReport? Canary { get; set; }

    public Func<TimeSpan, CancellationToken, ValueTask<bool>>? WakeAsync { get; set; }

    public RunnerPoolHealth Health => new(
        true,
        link.Connected,
        link.Problem ?? link.LastStatus?.Problem,
        link.LastStatus?.Runners ?? 0,
        link.LastStatus?.Spares ?? 0,
        link.LastStatus?.ResidentBytes ?? 0,
        link.LastStatusAt,
        CurrentCanary)
    {
        TotalCpuMilli = link.LastStatus?.TotalCpuMilli ?? 0,
        PerRunnerCpuMilli = link.LastStatus?.PerRunnerCpuMilli ?? 0,
        CpuCeilingMilli = link.LastStatus?.CpuCeilingMilli ?? 0,
        MemoryCeilingBytes = link.LastStatus?.MemoryCeilingBytes ?? 0,
        CpuNanoseconds = link.LastStatus?.CpuNanoseconds ?? 0,
        Shares = [.. (link.LastStatus?.Shares ?? []).Select(static share => new RunnerShare(share.Runner, share.ThrottledMilliseconds, share.Frozen))],
        RetiredRunners = link.RetiredRunners,
        LastRetireReason = link.LastRetireReason,
    };

    public IReadOnlyList<BusyRunner> Busy => [.. busy.Values];

    public void Track(RemoteRunner runner, FunctionInvocation? invocation)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (invocation is null)
        {
            _ = busy.TryRemove(runner.Id, out _);
            return;
        }

        busy[runner.Id] = new BusyRunner(runner.Id, invocation.ProjectId, invocation.InvocationId, IsBackground(invocation.Event));
    }

    public ValueTask<bool> SetLimitsAsync(FunctionCpuLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var background = busy.Values.Where(static runner => runner.Background).Select(static runner => runner.Runner).ToHashSet();
        return link.SendLimitsAsync(new LimitsMessage(limits.TotalCpuMilli, limits.PerRunnerCpuMilli, [.. limits.FrozenRunners.Where(background.Contains)], limits.MemoryLimitBytes), cancellationToken);
    }

    private CanaryReport? CurrentCanary => Canary is { } report && report.Generation == link.Generation ? report : null;

    public async ValueTask<RunnerLease> AcquireAsync(string projectId, FunctionLanguage language, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        if ((!link.Connected || CurrentCanary is not { Passed: true }) && WakeAsync is { } wake)
        {
            _ = await wake(options.SpawnTimeout, cancellationToken).ConfigureAwait(false);
        }

        if (!link.Connected)
        {
            return new RunnerUnavailable("functions_unavailable", link.Problem ?? "the functions launcher is not connected", TimeSpan.FromSeconds(2));
        }

        if (CurrentCanary is not { Passed: true })
        {
            return new RunnerUnavailable("functions_unavailable", "the startup self-test has not passed on this server", TimeSpan.FromSeconds(5));
        }

        ProjectRunners entry;
        lock (gate)
        {
            if (!projects.TryGetValue((projectId, language), out entry!))
            {
                entry = new ProjectRunners(options.MaxRunnersPerProject);
                projects[(projectId, language)] = entry;
            }
        }

        if (!await entry.Slots.WaitAsync(options.LeaseWait, cancellationToken).ConfigureAwait(false))
        {
            return new RunnerUnavailable("functions_busy", $"the project already runs {options.MaxRunnersPerProject} invocations on this server", TimeSpan.FromSeconds(1));
        }

        lock (entry.Idle)
        {
            while (entry.Idle.Count > 0)
            {
                var idle = entry.Idle.Pop();
                if (!idle.Lost)
                {
                    idle.Drain();
                    return idle;
                }
            }
        }

        SpawnOutcome spawned;
        try
        {
            spawned = await link.SpawnAsync(projectId, language, options.SpawnTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = entry.Slots.Release();
            throw;
        }

        switch (spawned)
        {
            case RemoteRunner runner:
                return runner;
            case RunnerUnavailable unavailable:
                _ = entry.Slots.Release();
                return unavailable;
        }

        _ = entry.Slots.Release();
        return new RunnerUnavailable("functions_unavailable", "no runner", TimeSpan.FromSeconds(1));
    }

    public void Release(RemoteRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _ = busy.TryRemove(runner.Id, out _);
        ProjectRunners? entry;
        lock (gate)
        {
            _ = projects.TryGetValue((runner.ProjectId, runner.Language), out entry);
        }

        if (entry is null)
        {
            runner.Stop();
            return;
        }

        if (!runner.Lost)
        {
            lock (entry.Idle)
            {
                entry.Idle.Push(runner);
            }
        }

        _ = entry.Slots.Release();
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var entry in projects.Values)
            {
                entry.Slots.Dispose();
            }

            projects.Clear();
        }
    }

    internal DateTimeOffset Now() => time.GetUtcNow();

    private static bool IsBackground(FunctionEvent value) => value switch
    {
        ScheduleEvent or ChangeEvent or QueueEvent or JobEvent => true,
        HttpEvent or CallEvent or TestEvent => false,
    };

    private sealed class ProjectRunners(int slots)
    {
        public SemaphoreSlim Slots { get; } = new(slots, slots);

        public Stack<RemoteRunner> Idle { get; } = new();
    }
}
