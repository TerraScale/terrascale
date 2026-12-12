using System.Globalization;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public sealed class AnalyticsCharts
{
    public AnalyticsCharts(IReadOnlyList<AnalyticsBucket> buckets, string range)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        var size = buckets.Count;
        var labels = new string[size];
        var times = new string[size];
        var requests = new double[size];
        var errors = new double[size];
        var p50 = new double[size];
        var p95 = new double[size];
        var p99 = new double[size];
        var bytesIn = new double[size];
        var bytesOut = new double[size];
        var axis = range is "7d" or "30d" ? "MMM d" : "HH:mm";
        var timestamp = range == "30d" ? "MMM d 'UTC'" : "MMM d HH:mm 'UTC'";
        for (var i = 0; i < size; i++)
        {
            var bucket = buckets[i];
            var utc = bucket.BucketStart.ToUniversalTime();
            labels[i] = utc.ToString(axis, CultureInfo.InvariantCulture);
            times[i] = utc.ToString(timestamp, CultureInfo.InvariantCulture);
            requests[i] = bucket.Requests;
            errors[i] = bucket.Errors;
            p50[i] = bucket.P50Ms;
            p95[i] = bucket.P95Ms;
            p99[i] = bucket.P99Ms;
            bytesIn[i] = bucket.BytesIn;
            bytesOut[i] = bucket.BytesOut;
            if (bucket.Requests > PeakRequests)
            {
                PeakRequests = bucket.Requests;
                PeakTime = times[i];
            }
        }

        Labels = labels;
        Times = times;
        Requests = [new ChartSeries("Requests", requests, DashboardTones.Accent)];
        Errors = [new ChartSeries("Errors", errors, DashboardTones.Danger)];
        Latency = [
            new ChartSeries("p50", p50, DashboardTones.Ok),
            new ChartSeries("p95", p95, DashboardTones.Accent),
            new ChartSeries("p99", p99, "violet"),
        ];
        Bandwidth = [
            new ChartSeries("In", bytesIn, DashboardTones.Info),
            new ChartSeries("Out", bytesOut, DashboardTones.Accent),
        ];
    }

    public IReadOnlyList<string> Labels { get; }
    public IReadOnlyList<string> Times { get; }
    public IReadOnlyList<ChartSeries> Requests { get; }
    public IReadOnlyList<ChartSeries> Errors { get; }
    public IReadOnlyList<ChartSeries> Latency { get; }
    public IReadOnlyList<ChartSeries> Bandwidth { get; }
    public long PeakRequests { get; }
    public string? PeakTime { get; }
}
