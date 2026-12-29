using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace TerraScale.Hosting;

internal static class AppTraceTiming
{
    private const int FastCacheMask = 255;
    private static readonly ConditionalWeakTable<AppTrace, OriginBox> Overflow = [];
    private static readonly Slot?[] FastCache = new Slot?[FastCacheMask + 1];
    private static readonly bool IsNanosecondClock = Stopwatch.Frequency == 1_000_000_000L;
    private static readonly double TicksToMicros = 1_000_000.0 / Stopwatch.Frequency;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Start(AppTrace? trace) =>
        trace is null ? 0 : Stopwatch.GetTimestamp();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Record(AppTrace? trace, string service, string operation, long startTimestamp, string outcome)
    {
        if (trace is null || startTimestamp == 0)
        {
            return;
        }

        var endTimestamp = Stopwatch.GetTimestamp();
        var origin = GetOrigin(trace, startTimestamp);
        var startUs = ToMicros(startTimestamp - origin);
        var durationUs = ToMicros(endTimestamp - startTimestamp);
        trace.Add(new AppSpan(service, operation, startUs, durationUs, outcome));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ToMicros(long deltaTicks)
    {
        if (deltaTicks <= 0)
        {
            return 0;
        }

        return IsNanosecondClock ? deltaTicks / 1000L : (long)(deltaTicks * TicksToMicros);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetOrigin(AppTrace trace, long fallbackOrigin)
    {
        var idx = RuntimeHelpers.GetHashCode(trace) & FastCacheMask;
        var cached = Volatile.Read(ref FastCache[idx]);
        if (cached is not null && ReferenceEquals(cached.Trace, trace))
        {
            return cached.Origin;
        }

        return GetOriginSlow(trace, idx, cached, fallbackOrigin);
    }

    private static long GetOriginSlow(AppTrace trace, int idx, Slot? previous, long fallbackOrigin)
    {
        if (previous is not null)
        {
            Overflow.TryAdd(previous.Trace, new OriginBox(previous.Origin));
        }

        long origin;
        if (Overflow.TryGetValue(trace, out var existing))
        {
            origin = existing.Origin;
        }
        else
        {
            origin = fallbackOrigin;
        }

        Volatile.Write(ref FastCache[idx], new Slot(trace, origin));
        return origin;
    }

    private sealed class Slot(AppTrace trace, long origin)
    {
        public AppTrace Trace { get; } = trace;
        public long Origin { get; } = origin;
    }

    private sealed class OriginBox(long origin)
    {
        public long Origin { get; } = origin;
    }
}
