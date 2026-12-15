using System.Globalization;

namespace TerraScale.Dashboard.Pages.Overview.Models;

public sealed class OverviewCharts
{
    public OverviewCharts(IReadOnlyList<AnalyticsBucket> buckets, string range, DateTimeOffset now, bool serverErrors = true)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        var size = buckets.Count;
        var labels = new string[size];
        var times = new string[size];
        var succeeded = new double[size];
        var errors = new double[size];
        var p50 = new double[size];
        var p95 = new double[size];
        var p99 = new double[size];
        var axis = range is "7d" or "30d" ? "MMM d" : "HH:mm";
        var stamp = range == "30d" ? "MMM d 'UTC'" : "MMM d HH:mm 'UTC'";
        int? peak = null;
        var step = size > 1 ? buckets[1].BucketStart - buckets[0].BucketStart : TimeSpan.Zero;
        for (var i = 0; i < size; i++)
        {
            var bucket = buckets[i];
            var utc = bucket.BucketStart.ToUniversalTime();
            labels[i] = utc.ToString(axis, CultureInfo.InvariantCulture);
            times[i] = utc.ToString(stamp, CultureInfo.InvariantCulture);
            succeeded[i] = Math.Max(0L, bucket.Requests - bucket.Errors);
            errors[i] = bucket.Errors;
            var timed = bucket.Requests > 0 && (bucket.P50Ms > 0d || bucket.P95Ms > 0d || bucket.P99Ms > 0d);
            p50[i] = timed ? bucket.P50Ms : double.NaN;
            p95[i] = timed ? bucket.P95Ms : double.NaN;
            p99[i] = timed ? bucket.P99Ms : double.NaN;
            if (bucket.Requests > PeakRequests)
            {
                PeakRequests = bucket.Requests;
                peak = i;
            }
        }

        if (size > 0 && step > TimeSpan.Zero && buckets[^1].BucketStart + step > now)
        {
            times[^1] += " · in progress";
        }

        PeakTime = peak is { } index ? times[index] : null;

        Labels = labels;
        Times = times;
        Requests =
        [
            new ChartSeries("Without errors", succeeded, DashboardTones.Accent),
            new ChartSeries("Errors", errors, serverErrors ? DashboardTones.Danger : DashboardTones.Warn),
        ];
        Latency =
        [
            new ChartSeries("p50", p50, "sky"),
            new ChartSeries("p95", p95, DashboardTones.Accent),
            new ChartSeries("p99", p99, "teal"),
        ];
    }

    public IReadOnlyList<string> Labels { get; }

    public IReadOnlyList<string> Times { get; }

    public IReadOnlyList<ChartSeries> Requests { get; }

    public IReadOnlyList<ChartSeries> Latency { get; }

    public long PeakRequests { get; }

    public string? PeakTime { get; }
}
