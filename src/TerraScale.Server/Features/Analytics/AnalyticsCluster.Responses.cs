namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsCluster
{
    private static ProjectAnalyticsResponse ToAnalytics(string projectId, string? database, ClusterRollup cluster, StorageBreakdown storage)
    {
        var rollup = cluster.Rollup;
        var totals = rollup.Totals;
        var end = rollup.Series.Count == 0 ? rollup.Window.EndEpoch : Math.Max(rollup.Window.EndEpoch, rollup.Series.Keys.Max() + rollup.Window.StepSeconds);
        var capacity = (int)Math.Max(0, (end - rollup.Window.StartEpoch) / rollup.Window.StepSeconds);
        var series = new List<AnalyticsSeriesPoint>(capacity);
        for (var bucket = rollup.Window.StartEpoch; bucket < end; bucket += rollup.Window.StepSeconds)
        {
            if (rollup.Series.TryGetValue(bucket, out var point))
            {
                var (p50, p95, p99, _) = LatencyHistogram.Percentiles(point.Histogram);
                series.Add(new AnalyticsSeriesPoint(
                    DateTimeOffset.FromUnixTimeSeconds(bucket),
                    point.Requests,
                    point.Errors,
                    point.BytesIn,
                    point.BytesOut,
                    p50,
                    p95,
                    p99));
            }
            else
            {
                series.Add(new AnalyticsSeriesPoint(
                    DateTimeOffset.FromUnixTimeSeconds(bucket),
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0));
            }
        }

        var endpoints = rollup.Endpoints
            .Where(static pair => pair.Value.Requests > 0)
            .OrderByDescending(static pair => pair.Value.Requests)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => new EndpointBreakdownItem(
                pair.Key,
                pair.Value.Requests,
                pair.Value.Errors,
                LatencyHistogram.Percentile(pair.Value.Histogram, 0.95),
                pair.Value.BytesOut))
            .ToArray();

        return new ProjectAnalyticsResponse(
            projectId,
            rollup.Window.Range,
            database,
            new AnalyticsTotals(
                totals.Requests,
                totals.Status2xx,
                totals.Status4xx,
                totals.Status5xx,
                ErrorRate(totals),
                totals.BytesIn,
                totals.BytesOut,
                LatencyHistogram.Stats(totals)),
            series,
            endpoints,
            storage,
            cluster.Coverage);
    }

    private static MetricsSummaryResponse ToSummary(string projectId, ClusterRollup cluster, StorageBreakdown storage)
    {
        var rollup = cluster.Rollup;
        var totals = rollup.Totals;
        var latency = LatencyHistogram.Stats(totals);
        return new MetricsSummaryResponse(
            projectId,
            rollup.Window.Range,
            totals.Requests,
            totals.Errors,
            ErrorRate(totals),
            latency.P50,
            latency.P95,
            latency.P99,
            totals.BytesIn,
            totals.BytesOut,
            storage.HotDbBytes,
            storage.ColdDbBytes,
            storage.BlobBytes,
            cluster.Coverage);
    }

    private static double ErrorRate(MetricTotals totals) =>
        totals.Requests == 0 ? 0 : Math.Round((double)totals.Errors / totals.Requests, 6, MidpointRounding.AwayFromZero);
}
