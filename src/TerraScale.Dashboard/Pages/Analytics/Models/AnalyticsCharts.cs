using System.Globalization;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public sealed class AnalyticsCharts
{
    public const string ServedLabel = "Served without 5xx";

    public const string ServedSuffix = "served without 5xx";

    public AnalyticsCharts(IReadOnlyList<AnalyticsBucket> buckets, string range)
        : this(buckets, range, null)
    {
    }

    public AnalyticsCharts(
        IReadOnlyList<AnalyticsBucket> buckets,
        string range,
        DateTimeOffset? now)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        var source = buckets.Count > 0 ? buckets : SynthesizeZeroBuckets(range, now ?? DateTimeOffset.UnixEpoch);
        var size = source.Count;
        var labels = new string[size];
        var times = new string[size];
        var ok = new double[size];
        var err4xx = new double[size];
        var err5xx = new double[size];
        var closed = new double[size];
        var errors = new double[size];
        var errorRate = new double[size];
        var servedRate = new double[size];
        var p50 = new double[size];
        var p95 = new double[size];
        var p99 = new double[size];
        var bytesIn = new double[size];
        var bytesOut = new double[size];
        var axis = range is "7d" or "30d" ? "MMM d" : "HH:mm";
        var timestamp = range == "30d" ? "MMM d 'UTC'" : "MMM d HH:mm 'UTC'";
        var split = HasStatusSplit(source);
        var anyClosed = false;
        var step = size > 1 ? source[1].BucketStart - source[0].BucketStart : TimeSpan.Zero;
        var hasData = buckets.Count > 0 && HasAnyData(source);
        int? peakIndex = null;
        for (var i = 0; i < size; i++)
        {
            var bucket = source[i];
            var utc = bucket.BucketStart.ToUniversalTime();
            labels[i] = utc.ToString(axis, CultureInfo.InvariantCulture);
            times[i] = utc.ToString(timestamp, CultureInfo.InvariantCulture);
            var requests = Math.Max(0L, bucket.Requests);
            var failed = Math.Max(0L, bucket.Errors);
            var client = split ? Math.Max(0L, bucket.Status4xx ?? 0L) : failed;
            var server = split ? Math.Max(0L, bucket.Status5xx ?? 0L) : 0L;
            var abandoned = split ? Math.Max(0L, bucket.ClientClosed ?? 0L) : 0L;
            anyClosed |= abandoned > 0L;
            ok[i] = Math.Max(0L, requests - failed - abandoned);
            err4xx[i] = client;
            err5xx[i] = server;
            closed[i] = abandoned;
            errors[i] = failed;
            errorRate[i] = requests > 0L ? Math.Clamp((double)failed / requests, 0d, 1d) : double.NaN;
            servedRate[i] = requests > 0L && split ? Math.Clamp((double)(requests - server) / requests * 100d, 0d, 100d) : double.NaN;
            var timed = requests > 0L && (bucket.P50Ms > 0d || bucket.P95Ms > 0d || bucket.P99Ms > 0d);
            p50[i] = timed ? bucket.P50Ms : double.NaN;
            p95[i] = timed ? bucket.P95Ms : double.NaN;
            p99[i] = timed ? bucket.P99Ms : double.NaN;
            bytesIn[i] = Math.Max(0L, bucket.BytesIn);
            bytesOut[i] = Math.Max(0L, bucket.BytesOut);
            if (requests > PeakRequests)
            {
                PeakRequests = requests;
                peakIndex = i;
            }
        }

        if (hasData && now is { } current && size > 0 && step > TimeSpan.Zero && source[^1].BucketStart + step > current)
        {
            times[^1] += " · in progress";
        }

        PeakTime = peakIndex is { } index ? times[index] : null;
        IsZeroBaseline = !hasData;
        Labels = labels;
        Times = times;
        Requests = split
            ? [
                new ChartSeries("OK", ok, "emerald"),
                new ChartSeries("4xx", err4xx, DashboardTones.Warn),
                new ChartSeries("5xx", err5xx, DashboardTones.Danger),
                .. anyClosed ? (ChartSeries[])[new ChartSeries("Client closed", closed, DashboardTones.Muted)] : [],
            ]
            : [
                new ChartSeries("OK", ok, "emerald"),
                new ChartSeries("Errors", err4xx, DashboardTones.Danger),
            ];
        Errors = [new ChartSeries("Errors", errors, DashboardTones.Danger)];
        ErrorRate = [new ChartSeries("Error rate", errorRate, DashboardTones.Danger)];
        SuccessRate = [new ChartSeries(ServedLabel, servedRate, "emerald")];
        Latency =
        [
            new ChartSeries("p50", p50, "sky"),
            new ChartSeries("p95", p95, "teal"),
            new ChartSeries("p99", p99, DashboardTones.Accent),
        ];
        Bandwidth =
        [
            new ChartSeries("In", bytesIn, "sky"),
            new ChartSeries("Out", bytesOut, DashboardTones.Accent),
        ];
    }

    public static AnalyticsCharts ZeroBaseline(string range, DateTimeOffset now) =>
        new(SynthesizeZeroBuckets(range, now), range, now);

    public static AnalyticsCharts FromSeries(
        IReadOnlyList<AnalyticsBucket>? buckets,
        string range,
        DateTimeOffset now) =>
        buckets is { Count: > 0 } series && HasAnyData(series)
            ? new AnalyticsCharts(series, range, now)
            : ZeroBaseline(range, now);

    public static bool HasAnyData(IReadOnlyList<AnalyticsBucket> buckets)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        for (var i = 0; i < buckets.Count; i++)
        {
            var bucket = buckets[i];
            if (bucket.Requests > 0L
                || bucket.Errors > 0L
                || bucket.BytesIn > 0L
                || bucket.BytesOut > 0L
                || bucket.P50Ms > 0d
                || bucket.P95Ms > 0d
                || bucket.P99Ms > 0d)
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasStatusSplit(IReadOnlyList<AnalyticsBucket> buckets)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        for (var i = 0; i < buckets.Count; i++)
        {
            if (buckets[i] is not { Status4xx: not null, Status5xx: not null })
            {
                return false;
            }
        }

        return true;
    }

    public static IReadOnlyList<AnalyticsBucket> SynthesizeZeroBuckets(string range, DateTimeOffset now)
    {
        var utc = now > DateTimeOffset.UnixEpoch ? now.ToUniversalTime() : DateTimeOffset.UnixEpoch;
        var (count, step) = range switch
        {
            "1h" => (60, TimeSpan.FromMinutes(1)),
            "7d" => (168, TimeSpan.FromHours(1)),
            "30d" => (30, TimeSpan.FromDays(1)),
            _ => (24, TimeSpan.FromHours(1)),
        };
        var end = FloorUtc(utc, step);
        var start = end - TimeSpan.FromTicks(step.Ticks * (count - 1));
        var buckets = new AnalyticsBucket[count];
        for (var i = 0; i < count; i++)
        {
            buckets[i] = new AnalyticsBucket(start + TimeSpan.FromTicks(step.Ticks * i), 0L, 0L, 0L, 0L, 0d, 0d, 0d)
            {
                Status2xx = 0L,
                Status4xx = 0L,
                Status5xx = 0L,
                ClientClosed = 0L,
                LatencySamples = 0L,
            };
        }

        return buckets;
    }

    public static string ServedPercent(long requests, long serverErrors)
    {
        if (requests <= 0L)
        {
            return "—";
        }

        var ratio = Math.Clamp((double)(requests - Math.Max(0L, serverErrors)) / requests, 0d, 1d);
        return ratio switch
        {
            >= 1d => "100%",
            >= 0.9999d => "99.99%",
            _ => (Math.Floor(ratio * 10000d) / 100d).ToString("0.##", CultureInfo.InvariantCulture) + "%",
        };
    }

    public static string LatencyGap(long? samples) => samples is > 0 and < MinLatencySamples
        ? $"Fewer than {MinLatencySamples} timed requests"
        : "No timed requests";

    public const long MinLatencySamples = 20;

    private static DateTimeOffset FloorUtc(DateTimeOffset utc, TimeSpan interval)
    {
        var ticks = utc.UtcTicks - (utc.UtcTicks % interval.Ticks);
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    public IReadOnlyList<string> Labels { get; }
    public IReadOnlyList<string> Times { get; }
    public IReadOnlyList<ChartSeries> Requests { get; }
    public IReadOnlyList<ChartSeries> Errors { get; }
    public IReadOnlyList<ChartSeries> ErrorRate { get; }
    public IReadOnlyList<ChartSeries> SuccessRate { get; }
    public IReadOnlyList<ChartSeries> Latency { get; }
    public IReadOnlyList<ChartSeries> Bandwidth { get; }
    public long PeakRequests { get; }
    public string? PeakTime { get; }
    public bool IsZeroBaseline { get; }
}
