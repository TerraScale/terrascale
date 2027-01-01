using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TerraScale.Functions.Runner;

namespace TerraScale.Functions.Capacity;

public sealed record FunctionCapacityReport(
    bool Enabled,
    bool Ready,
    int GuardLevel,
    double? CapacityRatio,
    double? MemoryRatioP95,
    double? CpuRatioP95,
    int Slots,
    int EffectiveSlots,
    int BackgroundSlots,
    int SlotsInUse,
    int BackgroundInUse,
    int WaitingInteractive,
    int WaitingBackground,
    double? QueueWaitP95Ms,
    long Admitted,
    long FunctionsBusy,
    long BusyServerFull,
    long BusyProjectConcurrency,
    long BusyGuardStopped,
    long Deferred,
    int ActiveProjects,
    int ResidentRunners,
    AppliedLimits Working,
    CapacityLimits Effective,
    long SentTotalCpuMilli,
    int FrozenRunners,
    DateTimeOffset? LimitsSentAt,
    GuardSnapshot Guard,
    long StopRefused,
    long StopDeferred);

public sealed partial class CapacityController(
    FunctionAdmission admission,
    DatabaseLatency latency,
    LatencyGuard guard,
    CapacitySettings settings,
    CapacityOptions options,
    PressureReader pressure,
    IRunnerPool pool,
    LauncherLink link,
    TimeProvider time,
    ILogger<CapacityController> logger) : BackgroundService
{
    private readonly Lock gate = new();
    private readonly Queue<(long At, double Memory)> ratios = new();
    private long sentGeneration = -1;
    private long sentAt;
    private DateTimeOffset? sentAtTime;
    private FunctionCpuLimits? sent;
    private AdmissionPolicy? policy;
    private bool quiet = true;
    private long grantsSeen;

    public FunctionCapacityReport Report()
    {
        var health = pool.Health;
        var snapshot = admission.Snapshot();
        var working = settings.Current;
        lock (gate)
        {
            var effective = working.Limits;
            double? memory = ratios.Count == 0 ? null : P95(ratios.Select(static sample => sample.Memory));
            var slotsRatio = (double)snapshot.Running / Math.Max(1, effective.Slots);
            var ratio = Math.Round(Math.Max(memory ?? 0, slotsRatio), 3);
            return new FunctionCapacityReport(
                true,
                health.Ready && policy is not null,
                (int)guard.Level,
                health.Ready ? ratio : null,
                memory,
                null,
                effective.Slots,
                policy?.Level == GuardLevel.Stopped ? 0 : policy?.Slots ?? 0,
                policy?.BackgroundSlots ?? 0,
                snapshot.Running,
                snapshot.RunningBackground,
                snapshot.WaitingInteractive,
                snapshot.WaitingBackground,
                snapshot.QueueWaitP95Ms,
                snapshot.Admitted,
                snapshot.BusyServerFull + snapshot.BusyProjectConcurrency + snapshot.BusyGuardStopped,
                snapshot.BusyServerFull,
                snapshot.BusyProjectConcurrency,
                snapshot.BusyGuardStopped,
                snapshot.DeferredTotal,
                snapshot.ActiveProjects,
                health.Runners,
                working,
                effective,
                sent?.TotalCpuMilli ?? 0,
                sent?.FrozenRunners.Count ?? 0,
                sentAtTime,
                guard.Snapshot(),
                snapshot.StopRefused,
                snapshot.StopDeferred);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Tick, time);
        try
        {
            do
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            admission.Apply(null);
        }
    }

    private async ValueTask TickAsync(CancellationToken cancellationToken)
    {
        var health = pool.Health;
        var working = settings.Current.Limits;
        var margin = working.Margin;
        Announce(guard.OnPressure(pressure.Read(), margin));
        var grants = admission.Grants;
        if (admission.Running > 0 || grants != grantsSeen)
        {
            quiet = false;
        }

        grantsSeen = grants;
        if (latency.TakeWindow(options.GuardWindow) is { } window)
        {
            Announce(guard.OnWindow(window, quiet, margin));
            quiet = admission.Running == 0;
        }

        CapacityLimits effective;
        lock (gate)
        {
            effective = working;
            ratios.Enqueue((time.GetTimestamp(), effective.MemoryBytes > 0 ? (double)health.ResidentBytes / effective.MemoryBytes : 0));
            while (ratios.Count > 0 && time.GetElapsedTime(ratios.Peek().At) > options.RatioWindow)
            {
                _ = ratios.Dequeue();
            }
        }

        var level = guard.Level;
        var next = health.Ready ? PolicyFor(effective, level) : null;
        lock (gate)
        {
            policy = next;
        }

        admission.Apply(next);
        if (link.Connected)
        {
            await SendLimitsAsync(effective, level, cancellationToken).ConfigureAwait(false);
        }
    }

    public void RefreshNow()
    {
        var health = pool.Health;
        var working = settings.Current.Limits;
        var next = health.Ready ? PolicyFor(working, guard.Level) : null;
        lock (gate)
        {
            policy = next;
        }

        admission.Apply(next);
    }

    private async ValueTask SendLimitsAsync(CapacityLimits effective, GuardLevel level, CancellationToken cancellationToken)
    {
        var total = level == GuardLevel.Normal ? effective.CpuMilli : Math.Max(1, effective.CpuMilli / 2);
        IReadOnlyList<uint> frozen = level == GuardLevel.Stopped
            ? [.. pool.Busy.Where(static runner => runner.Background).Select(static runner => runner.Runner).Order()]
            : [];
        var desired = new FunctionCpuLimits(total, Math.Max(1, total / 4), frozen, Hosting.ContainerResources.LauncherMemoryBytes(effective.MemoryBytes));
        var generation = link.Generation;
        bool due;
        lock (gate)
        {
            due = sent is null
                || sentGeneration != generation
                || sent.TotalCpuMilli != desired.TotalCpuMilli
                || sent.PerRunnerCpuMilli != desired.PerRunnerCpuMilli
                || sent.MemoryLimitBytes != desired.MemoryLimitBytes
                || !sent.FrozenRunners.SequenceEqual(desired.FrozenRunners)
                || time.GetElapsedTime(sentAt) >= options.LimitsResend;
        }

        if (!due || !await pool.SetLimitsAsync(desired, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        lock (gate)
        {
            sent = desired;
            sentGeneration = generation;
            sentAt = time.GetTimestamp();
            sentAtTime = time.GetUtcNow();
        }
    }

    private static AdmissionPolicy? PolicyFor(CapacityLimits limits, GuardLevel level) => level switch
    {
        GuardLevel.Normal => new AdmissionPolicy(limits.Slots, Math.Max(1, limits.Slots - Math.Max(1, limits.Slots / 4)), limits.MemoryBytes, limits.Plans, level),
        GuardLevel.Halved => new AdmissionPolicy(Math.Max(1, limits.Slots / 2), Math.Max(1, limits.Slots / 4), limits.MemoryBytes, limits.Plans, level),
        GuardLevel.Stopped => new AdmissionPolicy(0, 0, limits.MemoryBytes, limits.Plans, level),
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    private void Announce(GuardEvent? step)
    {
        switch (step)
        {
            case null:
                return;
            case { To: GuardLevel.Stopped }:
                if (guard.Snapshot().StopCause == "memory_pressure")
                {
                    LogMemoryStop(logger, step.From, step.Reason);
                }
                else
                {
                    LogStopped(logger, step.From, step.Reason);
                }

                return;
            case { } lowered when lowered.To > lowered.From:
                LogLowered(logger, lowered.From, lowered.To, lowered.Reason);
                return;
            case { } restored:
                var counts = admission.Snapshot();
                LogRestored(logger, restored.From, restored.To, restored.Reason, counts.StopRefused, counts.StopDeferred);
                return;
        }
    }

    private static double P95(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return Math.Round(sorted[(int)Math.Ceiling(0.95 * sorted.Length) - 1], 3);
    }

    [LoggerMessage(EventId = 8533, Level = LogLevel.Warning, Message = "Functions paused for database latency (from level {From}): {Reason}")]
    private static partial void LogStopped(ILogger logger, GuardLevel from, string reason);

    [LoggerMessage(EventId = 8534, Level = LogLevel.Warning, Message = "Functions paused for memory pressure (from level {From}): {Reason}")]
    private static partial void LogMemoryStop(ILogger logger, GuardLevel from, string reason);

    [LoggerMessage(EventId = 8531, Level = LogLevel.Warning, Message = "Functions lowered by the database latency guard from {From} to {To}: {Reason}")]
    private static partial void LogLowered(ILogger logger, GuardLevel from, GuardLevel to, string reason);

    [LoggerMessage(EventId = 8532, Level = LogLevel.Information, Message = "Function capacity restored from {From} to {To}: {Reason}. During the last pause {Refused} interactive requests were refused and {Deferred} background attempts deferred")]
    private static partial void LogRestored(ILogger logger, GuardLevel from, GuardLevel to, string reason, long refused, long deferred);
}
