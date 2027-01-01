namespace TerraScale.Functions.Capacity;

public sealed record GuardEvent(DateTimeOffset At, GuardLevel From, GuardLevel To, string Reason);

public sealed record OperationBaseline(double P95Ms, double P99Ms, int Windows);

public sealed record LatencyBaseline(OperationBaseline? Read, OperationBaseline? Write, DateTimeOffset UpdatedAt);

public sealed record PressureReading(double? SomeAvg10, double? FullAvg10, double? MemoryUtilization);

public sealed record GuardSnapshot(
    GuardLevel Level,
    LatencyBaseline? Baseline,
    LatencyWindow? LastWindow,
    int WindowsOverMargin,
    double? PressureSomeAvg10,
    DateTimeOffset? LevelSince,
    IReadOnlyList<GuardEvent> Events,
    double? PressureFullAvg10 = null,
    double? MemoryUtilization = null,
    string? StopCause = null);

public sealed class LatencyGuard
{
    public const int MinSamples = 20;
    public const int MinTailSamples = 100;
    public const int PressureTripTicks = 3;
    public const int PressureClearTicks = 3;
    public const double PressureSomeMinMemoryRatio = 0.55;
    private const int BaselineWindows = 10;
    private const int KeptEvents = 32;
    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly Queue<LatencyPercentiles> quietReads = new();
    private readonly Queue<LatencyPercentiles> quietWrites = new();
    private readonly Queue<GuardEvent> events = new();
    private GuardLevel level;
    private LatencyBaseline? baseline;
    private LatencyWindow? lastWindow;
    private int windowsOver;
    private PressureReading? pressure;
    private bool pressureHigh;
    private bool stoppedByPressure;
    private string? stopCause;
    private int pressureHighTicks;
    private int pressureLowTicks;
    private long levelSince;
    private long insideSince;
    private DateTimeOffset? levelSinceAt;

    public LatencyGuard(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        this.time = time;
        levelSince = time.GetTimestamp();
        insideSince = levelSince;
    }

    public TimeSpan WindowLength { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan RestoreInterval { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan BlamelessAfter { get; init; } = TimeSpan.FromMinutes(10);

    public GuardLevel Level
    {
        get
        {
            lock (gate)
            {
                return level;
            }
        }
    }

    public GuardSnapshot Snapshot()
    {
        lock (gate)
        {
            return new GuardSnapshot(
                level,
                baseline,
                lastWindow,
                windowsOver,
                pressure?.SomeAvg10,
                levelSinceAt,
                [.. events],
                pressure?.FullAvg10,
                pressure?.MemoryUtilization,
                stopCause);
        }
    }

    public GuardEvent? OnPressure(PressureReading? reading, GuardMargin margin)
    {
        ArgumentNullException.ThrowIfNull(margin);
        lock (gate)
        {
            pressure = reading;
            if (reading is not null && IsPressureHigh(reading, margin))
            {
                pressureHighTicks++;
                pressureLowTicks = 0;
                if (pressureHighTicks >= PressureTripTicks)
                {
                    pressureHigh = true;
                    if (level != GuardLevel.Stopped)
                    {
                        stoppedByPressure = true;
                        insideSince = time.GetTimestamp();
                        return StepLocked(GuardLevel.Stopped, PressureReason(reading, margin));
                    }
                }

                return null;
            }

            if (reading is null || IsPressureLow(reading, margin))
            {
                pressureLowTicks++;
                pressureHighTicks = 0;
                if (pressureHigh && pressureLowTicks >= PressureClearTicks)
                {
                    pressureHigh = false;
                    insideSince = time.GetTimestamp();
                }

                return null;
            }

            pressureHighTicks = 0;
            pressureLowTicks = 0;
            return null;
        }
    }

    public GuardEvent? OnWindow(LatencyWindow window, bool functionsQuiet, GuardMargin margin)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(margin);
        lock (gate)
        {
            lastWindow = window;
            var blameless = functionsQuiet && (level == GuardLevel.Normal || time.GetElapsedTime(levelSince) >= BlamelessAfter);
            var severe = baseline is { } current && !blameless ? Breach(window, current, margin, 2) : null;
            var breach = baseline is { } reference && !blameless ? Breach(window, reference, margin, 1) : null;
            if (blameless && !pressureHigh && (Remember(quietReads, window.Read) | Remember(quietWrites, window.Write)))
            {
                baseline = new LatencyBaseline(Summarize(quietReads), Summarize(quietWrites), window.EndedAt);
            }

            if (baseline is null)
            {
                windowsOver = 0;
                return pressureHigh ? null : RestoreLocked();
            }

            if (severe is not null)
            {
                windowsOver++;
                insideSince = time.GetTimestamp();
                stoppedByPressure = false;
                return level == GuardLevel.Stopped ? null : StepLocked(GuardLevel.Stopped, $"{severe} is above twice the release margin");
            }

            if (breach is not null)
            {
                windowsOver++;
                insideSince = time.GetTimestamp();
                stoppedByPressure = false;
                return windowsOver >= 2 && level == GuardLevel.Normal
                    ? StepLocked(GuardLevel.Halved, $"{breach} is above the release margin for {windowsOver} windows in a row")
                    : null;
            }

            if (windowsOver > 0)
            {
                insideSince = time.GetTimestamp();
            }

            windowsOver = 0;
            return pressureHigh ? null : RestoreLocked();
        }
    }

    private GuardEvent? RestoreLocked()
    {
        if (level == GuardLevel.Normal || windowsOver > 0)
        {
            return null;
        }

        var since = Math.Max(levelSince, insideSince);
        if (time.GetElapsedTime(since) < RestoreInterval)
        {
            return null;
        }

        var target = level == GuardLevel.Stopped ? GuardLevel.Halved : GuardLevel.Normal;
        var reason = level == GuardLevel.Stopped && stoppedByPressure
            ? $"memory pressure stayed within limit and database latency stayed inside the release margin for {RestoreInterval.TotalSeconds:0} s"
            : $"database latency stayed inside the release margin for {RestoreInterval.TotalSeconds:0} s";
        if (level == GuardLevel.Stopped)
        {
            stoppedByPressure = false;
        }

        return StepLocked(target, reason);
    }

    private static bool IsPressureHigh(PressureReading reading, GuardMargin margin) =>
        (reading.FullAvg10 is { } full && full > margin.PressurePercent)
        || (reading.SomeAvg10 is { } some
            && some > margin.PressurePercent
            && reading.MemoryUtilization is { } utilization
            && utilization >= PressureSomeMinMemoryRatio);

    private static bool IsPressureLow(PressureReading reading, GuardMargin margin)
    {
        var clearPercent = margin.PressurePercent / 2;
        var fullLow = reading.FullAvg10 is not { } full || full <= clearPercent;
        var someLow = reading.MemoryUtilization is not >= PressureSomeMinMemoryRatio
            || reading.SomeAvg10 is not { } some
            || some <= clearPercent;
        return fullLow && someLow;
    }

    private static string PressureReason(PressureReading reading, GuardMargin margin) =>
        reading.FullAvg10 is { } full && full > margin.PressurePercent
            ? $"memory pressure of the server container is {full:0.##} percent (full avg10), above {margin.PressurePercent:0.##} percent"
            : $"memory pressure of the server container is {reading.SomeAvg10:0.##} percent (some avg10) at {(reading.MemoryUtilization ?? 0) * 100:0.#} percent container memory, above {margin.PressurePercent:0.##} percent";

    private static string? Breach(LatencyWindow window, LatencyBaseline reference, GuardMargin margin, int multiple) =>
        Breach("read", window.Read, reference.Read, margin, multiple) ?? Breach("write", window.Write, reference.Write, margin, multiple);

    private static string? Breach(string name, LatencyPercentiles observed, OperationBaseline? reference, GuardMargin margin, int multiple)
    {
        if (reference is null || observed.Samples < MinSamples)
        {
            return null;
        }

        if (observed.Samples >= MinTailSamples && observed.P99Ms > margin.P99Limit(reference.P99Ms, multiple))
        {
            return $"database {name} p99 {observed.P99Ms:0.###} ms against a baseline of {reference.P99Ms:0.###} ms";
        }

        return observed.P95Ms > margin.P95Limit(reference.P95Ms, multiple)
            ? $"database {name} p95 {observed.P95Ms:0.###} ms against a baseline of {reference.P95Ms:0.###} ms"
            : null;
    }

    private static bool Remember(Queue<LatencyPercentiles> windows, LatencyPercentiles observed)
    {
        if (observed.Samples < MinSamples)
        {
            return false;
        }

        windows.Enqueue(observed);
        while (windows.Count > BaselineWindows)
        {
            _ = windows.Dequeue();
        }

        return true;
    }

    private static OperationBaseline? Summarize(Queue<LatencyPercentiles> windows) =>
        windows.Count == 0 ? null : new OperationBaseline(Median(windows.Select(static entry => entry.P95Ms)), Median(windows.Select(static entry => entry.P99Ms)), windows.Count);

    private GuardEvent StepLocked(GuardLevel target, string reason)
    {
        var step = new GuardEvent(time.GetUtcNow(), level, target, reason);
        if (target == GuardLevel.Stopped)
        {
            stopCause = stoppedByPressure ? "memory_pressure" : "database_latency";
        }
        else if (target == GuardLevel.Normal)
        {
            stopCause = null;
        }

        level = target;
        levelSince = time.GetTimestamp();
        levelSinceAt = step.At;
        events.Enqueue(step);
        while (events.Count > KeptEvents)
        {
            _ = events.Dequeue();
        }

        return step;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }
}
