using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TerraScale.Hosting;

internal static partial class NativeMemoryTuning
{
    private const int ClockThreadCpuTimeId = 3;
    private const int PrioProcess = 0;

    private static readonly long TrimIntervalTicks = Stopwatch.Frequency / 4;
    private static long lastTrimTimestamp;

    public static void ConfigureOnce()
    {
    }

    public static void TryLowerCurrentThreadPriority(int niceness)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            var tid = GetTid();
            if (tid > 0)
            {
                _ = SetPriority(PrioProcess, (uint)tid, Math.Clamp(niceness, 0, 19));
            }
        }
        catch (Exception)
        {
        }
    }

    public static void TryTrim(bool force = false)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (!force)
        {
            var prev = Volatile.Read(ref lastTrimTimestamp);
            if (now - prev < TrimIntervalTicks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref lastTrimTimestamp, now, prev) != prev)
            {
                return;
            }
        }
        else
        {
            Volatile.Write(ref lastTrimTimestamp, now);
        }

        try
        {
            _ = MallocTrim(0);
        }
        catch (Exception)
        {
        }
    }

    public static TimeSpan GetCurrentThreadCpuTime()
    {
        if (!OperatingSystem.IsLinux())
        {
            return TimeSpan.Zero;
        }

        if (ClockGetTime(ClockThreadCpuTimeId, out var ts) != 0)
        {
            return TimeSpan.Zero;
        }

        var ticks = ts.Seconds * TimeSpan.TicksPerSecond + ts.Nanoseconds / 100;
        return ticks > 0 ? TimeSpan.FromTicks(ticks) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int MallocTrim(nuint pad);

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    private static partial int ClockGetTime(int clkId, out Timespec tp);

    [LibraryImport("libc", EntryPoint = "gettid")]
    private static partial int GetTid();

    [LibraryImport("libc", EntryPoint = "setpriority")]
    private static partial int SetPriority(int which, uint who, int prio);
}
