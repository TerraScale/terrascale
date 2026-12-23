namespace TerraScale.Functions.Capacity;

public enum DatabaseOperation
{
    Read,
    Write,
}

public sealed record LatencyPercentiles(long Samples, double P95Ms, double P99Ms);

public sealed record LatencyWindow(DateTimeOffset EndedAt, TimeSpan Length, LatencyPercentiles Read, LatencyPercentiles Write);

public sealed class DatabaseLatency
{
    private const int Buckets = 180;
    private const double FirstBucketMs = 0.01;
    private static readonly double Growth = Math.Log(1.08);
    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private long[] reads = new long[Buckets];
    private long[] writes = new long[Buckets];
    private long windowStart;
    private double addedMs;

    public DatabaseLatency(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        this.time = time;
        windowStart = time.GetTimestamp();
    }

    public double AddedMilliseconds
    {
        get => Volatile.Read(ref addedMs);
        set => Volatile.Write(ref addedMs, Math.Max(0, value));
    }

    public void Record(DatabaseOperation operation, double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0)
        {
            return;
        }

        var histogram = operation switch
        {
            DatabaseOperation.Read => Volatile.Read(ref reads),
            DatabaseOperation.Write => Volatile.Read(ref writes),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        _ = Interlocked.Increment(ref histogram[Index(milliseconds + AddedMilliseconds)]);
    }

    public LatencyWindow? TakeWindow(TimeSpan length)
    {
        lock (gate)
        {
            var elapsed = time.GetElapsedTime(windowStart);
            if (elapsed < length)
            {
                return null;
            }

            var closedReads = Interlocked.Exchange(ref reads, new long[Buckets]);
            var closedWrites = Interlocked.Exchange(ref writes, new long[Buckets]);
            windowStart = time.GetTimestamp();
            return new LatencyWindow(time.GetUtcNow(), elapsed, Percentiles(closedReads), Percentiles(closedWrites));
        }
    }

    internal static int Index(double milliseconds) =>
        milliseconds <= FirstBucketMs ? 0 : Math.Min(Buckets - 1, (int)Math.Ceiling(Math.Log(milliseconds / FirstBucketMs) / Growth));

    internal static double UpperBound(int index) => Math.Round(FirstBucketMs * Math.Exp(index * Growth), 3);

    private static LatencyPercentiles Percentiles(long[] histogram)
    {
        var total = histogram.Sum();
        return total == 0 ? new LatencyPercentiles(0, 0, 0) : new LatencyPercentiles(total, Quantile(histogram, total, 0.95), Quantile(histogram, total, 0.99));
    }

    private static double Quantile(long[] histogram, long total, double quantile)
    {
        var rank = (long)Math.Ceiling(quantile * total);
        long seen = 0;
        for (var index = 0; index < histogram.Length; index++)
        {
            seen += histogram[index];
            if (seen >= rank)
            {
                return UpperBound(index);
            }
        }

        return UpperBound(histogram.Length - 1);
    }
}
