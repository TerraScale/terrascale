namespace TerraScale.Functions.Capacity;

public sealed record GuardEvent(DateTimeOffset At, GuardLevel From, GuardLevel To, string Reason);

public sealed record OperationBaseline(double P95Ms, double P99Ms, int Windows);

public sealed record LatencyBaseline(OperationBaseline? Read, OperationBaseline? Write, DateTimeOffset UpdatedAt);

public sealed record GuardSnapshot(
    GuardLevel Level,
    LatencyBaseline? Baseline,
    LatencyWindow? LastWindow,
    int WindowsOverMargin,
    double? PressureSomeAvg10,
    DateTimeOffset? LevelSince,
    IReadOnlyList<GuardEvent> Events);

public sealed class LatencyGuard
{
    public const int MinSamples = 20;
    public const int MinTailSamples = 100;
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
    private double? pressure;
    private bool pressureHigh;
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
            return new GuardSnapshot(level, baseline, lastWindow, windowsOver, pressure, levelSinceAt, [.. events]);
        }
    }

    public GuardEvent? OnPressure(double? someAvg10, GuardMargin margin)
    {
        ArgumentNullException.ThrowIfNull(margin);
        lock (gate)
        {
            pressure = someAvg10;
            pressureHigh = someAvg10 is { } value && value > margin.PressurePercent;
            if (pressureHigh && level != GuardLevel.Stopped)
            {
                return StepLocked(GuardLevel.Stopped, $"memory pressure of the server container is {someAvg10:0.##} percent (some avg10), above {margin.PressurePercent:0.##} percent");
            }

            return pressureHigh ? null : RestoreLocked();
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
                return level == GuardLevel.Stopped ? null : StepLocked(GuardLevel.Stopped, $"{severe} is above twice the release margin");
            }

            if (breach is not null)
            {
                windowsOver++;
                insideSince = time.GetTimestamp();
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
        return StepLocked(target, $"database latency stayed inside the release margin for {RestoreInterval.TotalSeconds:0} s");
    }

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
