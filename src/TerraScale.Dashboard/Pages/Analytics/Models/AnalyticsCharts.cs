using System.Globalization;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public sealed class AnalyticsCharts
{
    public AnalyticsCharts(IReadOnlyList<AnalyticsBucket> buckets, string range)
        : this(buckets, range, null, null)
    {
    }

    public AnalyticsCharts(
        IReadOnlyList<AnalyticsBucket> buckets,
        string range,
        DateTimeOffset? now,
        AnalyticsTotals? totals = null)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        var source = buckets.Count > 0 ? buckets : SynthesizeZeroBuckets(range, now ?? DateTimeOffset.UnixEpoch);
        var size = source.Count;
        var labels = new string[size];
        var times = new string[size];
        var ok2xx = new double[size];
        var err4xx = new double[size];
        var err5xx = new double[size];
        var errors = new double[size];
        var errorRate = new double[size];
        var successRate = new double[size];
        var p50 = new double[size];
        var p95 = new double[size];
        var p99 = new double[size];
        var bytesIn = new double[size];
        var bytesOut = new double[size];
        var axis = range is "7d" or "30d" ? "MMM d" : "HH:mm";
        var timestamp = range == "30d" ? "MMM d 'UTC'" : "MMM d HH:mm 'UTC'";
        var total4xx = totals?.Status4xx ?? 0L;
        var total5xx = totals?.Status5xx ?? 0L;
        var knownErrors = total4xx + total5xx;
        var step = size > 1 ? source[1].BucketStart - source[0].BucketStart : TimeSpan.Zero;
        var hasData = buckets.Count > 0 && HasAnyData(source);
        int? peakIndex = null;
        for (var i = 0; i < size; i++)
        {
            var bucket = source[i];
            var utc = bucket.BucketStart.ToUniversalTime();
            labels[i] = utc.ToString(axis, CultureInfo.InvariantCulture);
            times[i] = utc.ToString(timestamp, CultureInfo.InvariantCulture);
            var bucketRequests = Math.Max(0L, bucket.Requests);
            var bucketErrors = Math.Max(0L, bucket.Errors);
            var bucketOk = Math.Max(0L, bucketRequests - bucketErrors);
            ok2xx[i] = bucketOk;
            errors[i] = bucketErrors;
            if (bucketErrors == 0L)
            {
                err4xx[i] = 0d;
                err5xx[i] = 0d;
            }
            else if (knownErrors > 0L)
            {
                var clientShare = (double)total4xx / knownErrors;
                var client = Math.Clamp((long)Math.Round(bucketErrors * clientShare, MidpointRounding.AwayFromZero), 0L, bucketErrors);
                err4xx[i] = client;
                err5xx[i] = bucketErrors - client;
            }
            else
            {
                err4xx[i] = 0d;
                err5xx[i] = bucketErrors;
            }

            errorRate[i] = bucketRequests > 0L ? Math.Clamp((double)bucketErrors / bucketRequests, 0d, 1d) : 0d;
            successRate[i] = bucketRequests > 0L ? Math.Clamp((double)bucketOk / bucketRequests * 100d, 0d, 100d) : double.NaN;
            var timed = bucketRequests > 0L && (bucket.P50Ms > 0d || bucket.P95Ms > 0d || bucket.P99Ms > 0d);
            p50[i] = timed ? bucket.P50Ms : double.NaN;
            p95[i] = timed ? bucket.P95Ms : double.NaN;
            p99[i] = timed ? bucket.P99Ms : double.NaN;
            bytesIn[i] = Math.Max(0L, bucket.BytesIn);
            bytesOut[i] = Math.Max(0L, bucket.BytesOut);
            if (bucketRequests > PeakRequests)
            {
                PeakRequests = bucketRequests;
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
        Requests =
        [
            new ChartSeries("2xx", ok2xx, "emerald"),
            new ChartSeries("4xx", err4xx, DashboardTones.Warn),
            new ChartSeries("5xx", err5xx, DashboardTones.Danger),
        ];
        Errors = [new ChartSeries("Errors", errors, DashboardTones.Danger)];
        ErrorRate = [new ChartSeries("Error rate", errorRate, DashboardTones.Danger)];
        SuccessRate = [new ChartSeries("Success rate", successRate, "emerald")];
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
        new(SynthesizeZeroBuckets(range, now), range, now, null);

    public static AnalyticsCharts FromSeries(
        IReadOnlyList<AnalyticsBucket>? buckets,
        string range,
        DateTimeOffset now,
        AnalyticsTotals? totals = null) =>
        buckets is { Count: > 0 } series && HasAnyData(series)
            ? new AnalyticsCharts(series, range, now, totals)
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

    public static IReadOnlyList<AnalyticsBucket> SynthesizeZeroBuckets(string range, DateTimeOffset now)
    {
        var utc = now > DateTimeOffset.UnixEpoch ? now.ToUniversalTime() : DateTimeOffset.UnixEpoch;
        var (count, step, end) = range switch
        {
            "1h" => (12, TimeSpan.FromMinutes(5), FloorUtc(utc, TimeSpan.FromMinutes(5))),
            "7d" => (14, TimeSpan.FromHours(12), FloorUtc(utc, TimeSpan.FromHours(12))),
            "30d" => (15, TimeSpan.FromDays(2), FloorUtc(utc, TimeSpan.FromDays(1))),
            _ => (24, TimeSpan.FromHours(1), FloorUtc(utc, TimeSpan.FromHours(1))),
        };
        var start = end - TimeSpan.FromTicks(step.Ticks * (count - 1));
        var buckets = new AnalyticsBucket[count];
        for (var i = 0; i < count; i++)
        {
            buckets[i] = new AnalyticsBucket(start + TimeSpan.FromTicks(step.Ticks * i), 0L, 0L, 0L, 0L, 0d, 0d, 0d);
        }

        return buckets;
    }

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
