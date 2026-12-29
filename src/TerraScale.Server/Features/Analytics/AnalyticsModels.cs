namespace TerraScale.Server.Features.Analytics;

public sealed record LatencyStats(double P50, double P95, double P99, double Avg)
{
    public double MaxMs { get; init; }

    public long Samples { get; init; }
}

public sealed record AnalyticsTotals(
    long Requests,
    long Status2xx,
    long Status4xx,
    long Status5xx,
    double ErrorRate,
    long BytesIn,
    long BytesOut,
    LatencyStats LatencyMs)
{
    public long ClientClosed { get; init; }
}

public sealed record AnalyticsSeriesPoint(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors,
    long BytesIn,
    long BytesOut,
    double P50Ms,
    double P95Ms,
    double P99Ms)
{
    public long Status2xx { get; init; }

    public long Status4xx { get; init; }

    public long Status5xx { get; init; }

    public long ClientClosed { get; init; }

    public long LatencySamples { get; init; }

    public MessagingTraffic? Messaging { get; init; }
}

public sealed record MessagingTraffic(long QueueRequests, long RealtimeRequests, long Errors, long BytesOut);

public sealed record EndpointBreakdownItem(string EndpointGroup, long Requests, long Errors, double P95Ms, long BytesOut)
{
    public long LatencySamples { get; init; }

    public double AvgMs { get; init; }
}

public static class RouteKinds
{
    public const string Route = "route";

    public const string UnknownAddress = "unknown_address";

    public const string UnsupportedMethod = "unsupported_method";

    public const string NotRecorded = "not_recorded";

    public const string Summarized = "summarized";

    public const string Retired = "retired";
}

public sealed record RouteBreakdownItem(
    string Kind,
    string Name,
    string? Method,
    string? Route,
    string? Area,
    string EndpointGroup,
    long Requests,
    long Errors,
    double P95Ms,
    double AvgMs,
    long LatencySamples,
    long BytesOut)
{
    public DateTimeOffset? RecordedFrom { get; init; }
}

public sealed record StorageBreakdown(long HotDbBytes, long ColdDbBytes, long BlobBytes, long TotalBytes);

public sealed record ProjectAnalyticsResponse(
    string ProjectId,
    string Range,
    string? Database,
    AnalyticsTotals Totals,
    IReadOnlyList<AnalyticsSeriesPoint> Series,
    IReadOnlyList<EndpointBreakdownItem> Endpoints,
    StorageBreakdown Storage,
    AnalyticsCoverage Coverage)
{
    public IReadOnlyList<RouteBreakdownItem> Routes { get; init; } = [];
}

public sealed record MetricsSummaryResponse(
    string ProjectId,
    string Range,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    long BytesIn,
    long BytesOut,
    long HotDbBytes,
    long ColdDbBytes,
    long BlobBytes,
    AnalyticsCoverage Coverage)
{
    public long ClientClosed { get; init; }

    public long LatencySamples { get; init; }
}

public readonly record struct AnalyticsInvalidRange(string Range, string Message);

public readonly record struct AnalyticsStorageFailure(string Message);

public readonly record struct AnalyticsFlushed(int Buckets, long Requests, IReadOnlyDictionary<string, long> ProjectRequests);

public readonly record struct OriginUsage(long Requests, long RowsRead, long RowsWritten, long Frames, long BytesIn, long BytesOut)
{
    internal string? OwnerId { get; init; }
}

public readonly record struct PendingBillingDelta(string ProjectId, string Period, OriginUsage Usage, int Attempts, string Batch)
{
    public long Requests => Usage.Requests;
}

public readonly union PendingBillingOutcome(IReadOnlyList<PendingBillingDelta>, AnalyticsStorageFailure);

public readonly union AnalyticsFlushOutcome(AnalyticsFlushed, AnalyticsStorageFailure);

public readonly union StorageBreakdownOutcome(StorageBreakdown, AnalyticsStorageFailure);

public readonly union AnalyticsWindowOutcome(AnalyticsWindow, AnalyticsInvalidRange);

public readonly record struct MetricBucketKey(
    long MinuteEpoch,
    string ProjectId,
    string Database,
    string EndpointGroup,
    string Region,
    string Endpoint);

public readonly record struct MetricDelta(MetricBucketKey Key, MetricTotals Totals);

public readonly record struct AnalyticsWindow(
    string Range,
    string Table,
    long StartEpoch,
    long EndEpoch,
    long StepSeconds)
{
    public const string MinuteTable = "metrics_1m";

    public const string HourTable = "metrics_1h";

    public static AnalyticsWindowOutcome Resolve(string? range, DateTimeOffset now)
    {
        var epoch = now.ToUnixTimeSeconds();
        var normalized = string.IsNullOrWhiteSpace(range) ? "1h" : range.Trim().ToLowerInvariant();
        return normalized switch
        {
            "1h" => Build(normalized, MinuteTable, epoch, 60, 60),
            "24h" => Build(normalized, HourTable, epoch, 3600, 24),
            "7d" => Build(normalized, HourTable, epoch, 3600, 168),
            "30d" => Build(normalized, HourTable, epoch, 86400, 30),
            var other => new AnalyticsInvalidRange(other, "range must be one of 1h, 24h, 7d, 30d."),
        };
    }

    public long Floor(long epoch) => epoch - Mod(epoch, StepSeconds);

    public static long Floor(long epoch, long step) => epoch - Mod(epoch, step);

    private static long Mod(long value, long step) => ((value % step) + step) % step;

    private static AnalyticsWindow Build(string range, string table, long epoch, long step, int points)
    {
        var end = Floor(epoch, step) + step;
        return new AnalyticsWindow(range, table, end - (step * points), end, step);
    }
}

public sealed class MetricTotals
{
    public const int HistogramBuckets = 16;

    public const int LegacyHistogramBuckets = 12;

    public long Requests { get; set; }

    public long Status2xx { get; set; }

    public long Status4xx { get; set; }

    public long Status5xx { get; set; }

    public long BytesIn { get; set; }

    public long BytesOut { get; set; }

    public long LatencySumUs { get; set; }

    public long MaxLatencyUs { get; set; }

    public long ClientClosed { get; set; }

    public long[] Histogram { get; } = new long[HistogramBuckets];

    public long Errors => Status4xx + Status5xx;

    public bool IsEmpty => Requests == 0 && BytesIn == 0 && BytesOut == 0 && LatencySumUs == 0 && HistogramEmpty();

    public void Add(MetricTotals other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Requests += other.Requests;
        Status2xx += other.Status2xx;
        Status4xx += other.Status4xx;
        Status5xx += other.Status5xx;
        BytesIn += other.BytesIn;
        BytesOut += other.BytesOut;
        LatencySumUs += other.LatencySumUs;
        MaxLatencyUs = Math.Max(MaxLatencyUs, other.MaxLatencyUs);
        ClientClosed += other.ClientClosed;
        for (var i = 0; i < HistogramBuckets; i++)
        {
            Histogram[i] += other.Histogram[i];
        }
    }

    private bool HistogramEmpty()
    {
        for (var i = 0; i < HistogramBuckets; i++)
        {
            if (Histogram[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}

public static class LatencyHistogram
{
    public const long MinSamples = 20;

    private static readonly double[] UpperBoundsMs = [1, 2, 5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, 30000, 60000];
    private static readonly long[] UpperBoundsUs = [1_000, 2_000, 5_000, 10_000, 25_000, 50_000, 100_000, 250_000, 500_000, 1_000_000, 2_500_000, 5_000_000, 10_000_000, 30_000_000, 60_000_000];

    public static int IndexFor(long latencyUs)
    {
        var bounds = UpperBoundsUs;
        for (var i = 0; i < bounds.Length; i++)
        {
            if (latencyUs <= bounds[i])
            {
                return i;
            }
        }

        return bounds.Length;
    }

    internal static (double P50, double P95, double P99, long Timed) Percentiles(MetricTotals totals)
    {
        var cursor = new HistogramCursor(totals.Histogram, totals.MaxLatencyUs);
        return cursor.Total < MinSamples
            ? (0, 0, 0, cursor.Total)
            : (cursor.At(0.50), cursor.At(0.95), cursor.At(0.99), cursor.Total);
    }

    public static LatencyStats Stats(MetricTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        var (p50, p95, p99, timed) = Percentiles(totals);
        var avg = timed == 0 ? 0 : Round(totals.LatencySumUs / 1000.0 / timed);
        return new LatencyStats(p50, p95, p99, avg)
        {
            MaxMs = Round(totals.MaxLatencyUs / 1000.0),
            Samples = timed,
        };
    }

    private struct HistogramCursor
    {
        private readonly long[] _counts;
        private readonly double _maxMs;
        private int _index;
        private long _cumulative;

        public HistogramCursor(long[] counts, long maxUs)
        {
            _counts = counts;
            _maxMs = maxUs / 1000.0;
            foreach (var count in counts) { Total += count; }
        }

        public long Total { get; }

        public double At(double quantile)
        {
            if (Total == 0) { return 0; }

            var target = quantile * Total;
            while (_index < _counts.Length)
            {
                var count = _counts[_index];
                if (count > 0 && _cumulative + count >= target)
                {
                    var lower = _index == 0 ? 0 : UpperBoundsMs[_index - 1];
                    var upper = _index < UpperBoundsMs.Length ? UpperBoundsMs[_index] : UpperBoundsMs[^1];
                    if (_cumulative + count == Total && _maxMs > lower)
                    {
                        if (count == 1) { return Round(_maxMs); }
                        upper = _maxMs;
                    }

                    var fraction = Math.Clamp((target - _cumulative) / count, 0, 1);
                    return Round(lower + ((upper - lower) * fraction));
                }

                _cumulative += count;
                _index++;
            }

            return UpperBoundsMs[^1];
        }
    }

    public static double Round(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);
}
