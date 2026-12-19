using System.Globalization;
using TerraScale.Dashboard.Pages.Analytics.Models;

namespace TerraScale.Dashboard.Pages.Overview.Models;

public sealed class OverviewCharts
{
    public OverviewCharts(
        IReadOnlyList<AnalyticsBucket> buckets,
        string range,
        DateTimeOffset now,
        bool serverErrors = true,
        AnalyticsTotals? totals = null)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        var source = buckets.Count > 0 ? buckets : AnalyticsCharts.SynthesizeZeroBuckets(range, now);
        var size = source.Count;
        var labels = new string[size];
        var times = new string[size];
        var ok2xx = new double[size];
        var err4xx = new double[size];
        var err5xx = new double[size];
        var errors = new double[size];
        var p50 = new double[size];
        var p95 = new double[size];
        var p99 = new double[size];
        var bytesIn = new double[size];
        var bytesOut = new double[size];
        var axis = range is "7d" or "30d" ? "MMM d" : "HH:mm";
        var stamp = range == "30d" ? "MMM d 'UTC'" : "MMM d HH:mm 'UTC'";
        var total4xx = totals?.Status4xx ?? 0L;
        var total5xx = totals?.Status5xx ?? 0L;
        var knownErrors = total4xx + total5xx;
        var hasData = buckets.Count > 0 && AnalyticsCharts.HasAnyData(source);
        int? peak = null;
        var step = size > 1 ? source[1].BucketStart - source[0].BucketStart : TimeSpan.Zero;
        for (var i = 0; i < size; i++)
        {
            var bucket = source[i];
            var utc = bucket.BucketStart.ToUniversalTime();
            labels[i] = utc.ToString(axis, CultureInfo.InvariantCulture);
            times[i] = utc.ToString(stamp, CultureInfo.InvariantCulture);
            var bucketRequests = Math.Max(0L, bucket.Requests);
            var bucketErrors = Math.Max(0L, bucket.Errors);
            ok2xx[i] = Math.Max(0L, bucketRequests - bucketErrors);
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
            else if (serverErrors)
            {
                err4xx[i] = 0d;
                err5xx[i] = bucketErrors;
            }
            else
            {
                err4xx[i] = bucketErrors;
                err5xx[i] = 0d;
            }

            var timed = bucketRequests > 0L && (bucket.P50Ms > 0d || bucket.P95Ms > 0d || bucket.P99Ms > 0d);
            p50[i] = timed ? bucket.P50Ms : double.NaN;
            p95[i] = timed ? bucket.P95Ms : double.NaN;
            p99[i] = timed ? bucket.P99Ms : double.NaN;
            bytesIn[i] = Math.Max(0L, bucket.BytesIn);
            bytesOut[i] = Math.Max(0L, bucket.BytesOut);
            if (bucketRequests > PeakRequests)
            {
                PeakRequests = bucketRequests;
                peak = i;
            }
        }

        if (hasData && size > 0 && step > TimeSpan.Zero && source[^1].BucketStart + step > now)
        {
            times[^1] += " · in progress";
        }

        PeakTime = peak is { } index ? times[index] : null;
        IsZeroBaseline = !hasData;
        Labels = labels;
        Times = times;
        Requests =
        [
            new ChartSeries("2xx", ok2xx, "emerald"),
            new ChartSeries("4xx", err4xx, DashboardTones.Warn),
            new ChartSeries("5xx", err5xx, DashboardTones.Danger),
        ];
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
        Errors =
        [
            new ChartSeries("Errors", errors, DashboardTones.Danger),
        ];
    }

    public static OverviewCharts ZeroBaseline(string range, DateTimeOffset now) =>
        new(AnalyticsCharts.SynthesizeZeroBuckets(range, now), range, now, false, null);

    public IReadOnlyList<string> Labels { get; }

    public IReadOnlyList<string> Times { get; }

    public IReadOnlyList<ChartSeries> Requests { get; }

    public IReadOnlyList<ChartSeries> Latency { get; }

    public IReadOnlyList<ChartSeries> Bandwidth { get; }

    public IReadOnlyList<ChartSeries> Errors { get; }

    public long PeakRequests { get; }

    public string? PeakTime { get; }

    public bool IsZeroBaseline { get; }
}
