using Jint;
using System.Runtime.InteropServices;

namespace TerraScale.Functions.JavaScript;

internal sealed class CpuConstraint(TimeSpan budget) : Constraint
{
    private TimeSpan start = ThreadClock.Now();

    public TimeSpan Used => ThreadClock.Now() - start;

    public override bool IsAmortizable => true;

    public override void Check()
    {
        var used = Used;
        if (used > budget)
        {
            throw new LimitBreach("cpu", (long)budget.TotalMilliseconds, (long)used.TotalMilliseconds);
        }
    }

    public override void Reset()
    {
    }

    public void Restart() => start = ThreadClock.Now();
}

internal sealed class HeapConstraint(long budget, long baseline) : Constraint
{
    public const long YoungSlack = 4L << 20;
    public const long FullSlack = 16L << 20;
    private static long collected = -1;
    private static long fullyCollected = -1;
    private readonly long step = Math.Max(1L << 20, budget / 16);
    private long allocatedAtMeasure = GC.GetAllocatedBytesForCurrentThread();

    public static long Baseline()
    {
        var total = GC.GetTotalMemory(false);
        if (Volatile.Read(ref collected) >= 0 && total - Volatile.Read(ref collected) <= YoungSlack)
        {
            return total;
        }

        GC.Collect(1, GCCollectionMode.Forced, true, false);
        total = GC.GetTotalMemory(false);
        if (Volatile.Read(ref fullyCollected) < 0 || total - Volatile.Read(ref fullyCollected) > FullSlack)
        {
            GC.Collect(2, GCCollectionMode.Forced, true, false);
            total = GC.GetTotalMemory(false);
            Volatile.Write(ref fullyCollected, total);
        }

        Volatile.Write(ref collected, total);
        return total;
    }

    public void Observe() => Peak = Math.Max(Peak, GC.GetTotalMemory(false) - baseline);

    public long Peak { get; private set; }

    public override bool IsAmortizable => false;

    public override void Check()
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        if (allocated - allocatedAtMeasure < step)
        {
            return;
        }

        allocatedAtMeasure = allocated;
        Measure(false);
    }

    public override void Reset()
    {
    }

    public void Measure(bool force)
    {
        var used = GC.GetTotalMemory(false) - baseline;
        if (used <= budget && !force)
        {
            Peak = Math.Max(Peak, used);
            return;
        }

        if (used > budget)
        {
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            used = GC.GetTotalMemory(false) - baseline;
        }

        Peak = Math.Max(Peak, used);
        if (used > budget)
        {
            throw new LimitBreach("memory", budget, used);
        }
    }
}

internal static partial class ThreadClock
{
    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    private static partial int ClockGetTime(int clock, out TimeSpec time);

    public static TimeSpan Now() =>
        ClockGetTime(3, out var time) == 0
            ? TimeSpan.FromTicks((time.Seconds * TimeSpan.TicksPerSecond) + (time.Nanoseconds / 100))
            : TimeSpan.Zero;
}
